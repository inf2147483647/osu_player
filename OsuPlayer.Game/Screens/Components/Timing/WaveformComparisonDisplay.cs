using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input.Events;
using osu.Game.Beatmaps;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Overlays;
using OsuPlayer.Game.Music;
using OsuPlayer.Game.Music.BeatSync;
using osuTK;
using osuTK.Graphics;

namespace OsuPlayer.Game.Screens.Components.Timing
{
    /// <summary>
    /// Port of osu! editor's <c>WaveformComparisonDisplay</c>（节拍器右侧那块逐拍波形）：
    ///
    ///  - 固定 <see cref="total_waveforms"/> 行，每行显示以某一拍为中心的同一段音频，行与行之间错开一拍，
    ///    白线对齐所有行的拍点，方便用眼睛比较每一拍是否踩在鼓点上；
    ///  - 中间一行底色提亮，表示「当前拍」；超出所选控制点区间的行淡到 0.2；
    ///  - 左侧是相对所选控制点起点的拍号（18、19、20…），与 osu! 一致；
    ///  - 不悬停且未锁定时跟随播放位置；悬停时用鼠标横向扫过整个区间；点击锁定（红框 + Locked）。
    ///
    /// 与 osu! 的差别：波形来自本播放器自己的 <see cref="WaveformPeaks"/>（下载音频时顺带生成），
    /// 区间取自 timing 编辑器的模型（所选行的 BPM、下一条红线的位置）。
    /// </summary>
    public partial class WaveformComparisonDisplay : CompositeDrawable
    {
        private const int total_waveforms = 8;
        private const float corner_radius = 5;

        /// <summary>官方 <c>visible_width = 300</c>：每行显示 300ms 的音频。</summary>
        private const double visible_width = 300;

        /// <summary>
        /// 波形提前量：与拍点分析用的起音峰补偿一致（详见 <see cref="BeatAnalyser.OnsetPeakLatencyMs"/>）。
        /// 若只照搬 osu! 的 20ms，指示器会比波峰早 26ms。
        /// </summary>
        private const double waveform_visual_offset = BeatAnalyser.OnsetPeakLatencyMs;

        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        [Resolved]
        private IBeatSyncProvider beatSync { get; set; } = null!;

        private readonly WaveformRow[] rows = new WaveformRow[total_waveforms];

        private readonly BindableBool displayLocked = new BindableBool();

        private LockedOverlay lockedOverlay = null!;

        private IReadOnlyList<BeatTimingLine> lines = Array.Empty<BeatTimingLine>();
        private int selectedIndex = -1;

        private double groupStart;
        private double groupEnd = 1;
        private double beatLength = 500;
        private double displayedTime;

        public WaveformComparisonDisplay()
        {
            RelativeSizeAxes = Axes.Both;
            Masking = true;
            CornerRadius = corner_radius;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            for (int i = 0; i < total_waveforms; i++)
            {
                rows[i] = new WaveformRow(i == total_waveforms / 2)
                {
                    RelativeSizeAxes = Axes.Both,
                    RelativePositionAxes = Axes.Both,
                    Height = 1f / total_waveforms,
                    Y = (float)i / total_waveforms,
                };

                AddInternal(rows[i]);
            }

            // 官方用的是 Circle（两端带圆角的白色对齐线）。
            AddInternal(new Circle
            {
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Colour = Color4.White,
                RelativeSizeAxes = Axes.Y,
                Width = 3,
            });

            AddInternal(lockedOverlay = new LockedOverlay());
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            displayLocked.BindValueChanged(locked =>
            {
                if (locked.NewValue)
                    lockedOverlay.Show();
                else
                    lockedOverlay.Hide();
            }, true);

            ((MusicBeatSyncProvider)beatSync).Waveform.BindValueChanged(_ => updatePeaks(), true);
        }

        private void updatePeaks()
        {
            WaveformPeaks? peaks = ((MusicBeatSyncProvider)beatSync).Waveform.Value;

            foreach (WaveformRow row in rows)
            {
                // 行里的波形在各自的 [BackgroundDependencyLoader] 里创建，父级加载完成前可能还没就绪。
                if (row.IsLoaded)
                    row.Waveform.Peaks = peaks;
            }
        }

        /// <summary>
        /// 由 timing 编辑器在选中行 / 时间轴变化时调用：决定逐拍波形的参考 BPM 与区间。
        /// </summary>
        public void SetGroup(IReadOnlyList<BeatTimingLine> allLines, int index)
        {
            lines = allLines;
            selectedIndex = index;

            if (index < 0 || index >= allLines.Count)
                return;

            BeatTimingLine selected = allLines[index];
            groupStart = selected.TimeMs;

            // 效果线本身没有 BPM：借用它之前最近的一条红线，否则整块会退化成 120 BPM。
            BeatTimingLine? tempo = selected.Uninherited
                ? selected
                : allLines.Where(l => l.Uninherited && l.TimeMs <= selected.TimeMs).LastOrDefault();

            beatLength = tempo is { BeatLengthMs: > 0 } ? tempo.BeatLengthMs : 500;

            BeatTimingLine? next = allLines
                                  .Where(l => l.Uninherited && l.TimeMs > selected.TimeMs)
                                  .OrderBy(l => l.TimeMs)
                                  .FirstOrDefault();

            groupEnd = next?.TimeMs ?? player.CurrentTrack?.Length ?? groupStart + beatLength * 16;
            displayedTime = groupStart;
        }

        protected override void Update()
        {
            base.Update();

            if (selectedIndex < 0 || !rows[0].IsLoaded)
                return;

            // 波形可能比这个控件更晚就绪（下载 / 解码在后台），每帧同步一次引用即可，不依赖事件时序。
            updatePeaks();

            if (!IsHovered && !displayLocked.Value)
                displayedTime = groupStart + Math.Floor((player.CurrentTimeMs.Value - groupStart) / beatLength) * beatLength;

            // 与官方一致：每行固定显示 300ms 的音频，以该拍为中心（再加上 WAVEFORM_VISUAL_OFFSET）；
            // 行与行之间错开一拍，白线对齐所有行的拍点。
            double visibleMs = visible_width;

            for (int i = 0; i < total_waveforms; i++)
            {
                double rowTime = displayedTime + (i - total_waveforms / 2) * beatLength;

                rows[i].BeatIndex = (int)Math.Round((rowTime - groupStart) / beatLength);
                rows[i].Waveform.StartMs = rowTime - visibleMs / 2 + waveform_visual_offset;
                rows[i].Waveform.DurationMs = visibleMs;
                rows[i].Alpha = rowTime < groupStart || rowTime > groupEnd ? 0.2f : 1;
            }
        }

        protected override bool OnHover(HoverEvent e) => true;

        protected override bool OnMouseMove(MouseMoveEvent e)
        {
            if (!displayLocked.Value && DrawWidth > 0)
            {
                // 与官方一致：横向扫过整首歌的拍数（悬停时暂停自动跟随）。
                double trackLength = player.CurrentTrack?.Length ?? 0;
                int totalBeatsAvailable = (int)((trackLength - groupStart) / beatLength);

                displayedTime = groupStart + (int)(e.MousePosition.X / DrawWidth * totalBeatsAvailable) * beatLength;
            }

            return base.OnMouseMove(e);
        }

        protected override bool OnClick(ClickEvent e)
        {
            displayLocked.Toggle();
            return true;
        }

        internal partial class LockedOverlay : CompositeDrawable
        {
            private OsuSpriteText text = null!;

            [BackgroundDependencyLoader]
            private void load(OsuColour colours)
            {
                RelativeSizeAxes = Axes.Both;
                Masking = true;
                CornerRadius = corner_radius;
                BorderColour = colours.Red;
                BorderThickness = 3;
                Alpha = 0;

                InternalChildren = new Drawable[]
                {
                    new Box
                    {
                        AlwaysPresent = true,
                        RelativeSizeAxes = Axes.Both,
                        Alpha = 0,
                    },
                    new Container
                    {
                        Anchor = Anchor.TopRight,
                        Origin = Anchor.TopRight,
                        AutoSizeAxes = Axes.Both,
                        Children = new Drawable[]
                        {
                            new Box
                            {
                                Colour = colours.Red,
                                RelativeSizeAxes = Axes.Both,
                            },
                            text = new OsuSpriteText
                            {
                                Colour = colours.GrayF,
                                Text = "Locked",
                                Margin = new MarginPadding(5),
                                Shadow = false,
                                Font = OsuFont.Default.With(size: 12, weight: FontWeight.SemiBold),
                            },
                        },
                    },
                };
            }

            public override void Show()
            {
                this.FadeIn(100, Easing.OutQuint);

                text
                    .FadeIn().Then().Delay(600)
                    .FadeOut().Then().Delay(600)
                    .Loop();
            }

            public override void Hide()
            {
                this.FadeOut(100, Easing.OutQuint);
            }
        }

        internal partial class WaveformRow : CompositeDrawable
        {
            private readonly bool isMainRow;

            private OsuSpriteText beatIndexText = null!;

            public WaveformBars Waveform { get; private set; } = null!;

            [Resolved]
            private OverlayColourProvider colourProvider { get; set; } = null!;

            public WaveformRow(bool isMainRow)
            {
                this.isMainRow = isMainRow;

                Masking = true;
            }

            [BackgroundDependencyLoader]
            private void load()
            {
                InternalChildren = new Drawable[]
                {
                    new Box
                    {
                        Colour = colourProvider.Background2,
                        Alpha = isMainRow ? 1 : 0,
                        RelativeSizeAxes = Axes.Both,
                    },
                    Waveform = new WaveformBars
                    {
                        RelativeSizeAxes = Axes.Both,
                        BarColour = colourProvider.Colour1,
                    },
                    beatIndexText = new OsuSpriteText
                    {
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Padding = new MarginPadding(5),
                        Colour = colourProvider.Content2,
                    },
                };
            }

            public int BeatIndex
            {
                set => beatIndexText.Text = value.ToString();
            }
        }
    }
}
