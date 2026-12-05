using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Game.Beatmaps;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Overlays;
using osu.Game.Screens.Edit;
using osu.Game.Screens.Edit.Compose.Components.Timeline;
using OsuPlayer.Game.Music;
using OsuPlayer.Game.Music.BeatSync;
using osuTK;
using osuTK.Graphics;
using osuTK.Input;

namespace OsuPlayer.Game.Screens.Components.Timing
{
    /// <summary>
    /// Port of osu! editor's <c>TimelineArea</c>/<c>Timeline</c> 顶部频谱条（timing 编辑打开时出现在顶栏下方，
    /// 横跨整个窗口）：
    ///
    ///  - 以播放位置为中心滚动显示当前曲目的波形（<see cref="WaveformBars"/>），中心是固定的
    ///    <see cref="CentreMarker"/>，与 osu! 一样「时间轴从指针下走过」；
    ///  - 拍线按 <see cref="BindableBeatDivisor"/> 细分：整拍白、半拍红、1/4 蓝…，小节线加宽并占满高度，
    ///    颜色/粗细直接复用 osu! 的 <c>BindableBeatDivisor.GetColourFor/GetSize/GetDivisorForBeatIndex</c>；
    ///  - 右侧一列放大/缩小按钮（对应官方 timeline 的放大镜），再右侧是节拍分数控件（官方 1/4 + common）；
    ///  - 在条上按下 / 拖动会把播放位置定位到指针所指的时间（拖动时窗口冻结，指针下方就是目标时间），
    ///    滚轮缩放可见范围。
    /// </summary>
    public partial class TimingTimeline : VisibilityContainer
    {
        public const float HEIGHT = 80;

        private const float zoom_column_width = 35;
        private const float divisor_column_width = 120;

        /// <summary>可见范围（毫秒）默认值与上下限，与 osu! 的 6000ms / 500..20000 一致。</summary>
        private const double default_visible_ms = 6000;

        private const double min_visible_ms = 500;
        private const double max_visible_ms = 20000;

        /// <summary>
        /// 波形相对时间轴的提前量（ms）。osu! 用的是 20ms（补偿音频输出延迟），
        /// 但本项目的拍点由 <see cref="BeatAnalyser"/> 分析得到、已整体提前
        /// <see cref="BeatAnalyser.OnsetPeakLatencyMs"/>（起音峰补偿），
        /// 波形必须用同一个量提前，否则「听起来对齐」时指示器会落在波峰前面。
        /// </summary>
        private const double waveform_visual_offset = BeatAnalyser.OnsetPeakLatencyMs;

        /// <summary>预分配的拍线上限：再稀的细分也够用，避免每帧新建 Drawable。</summary>
        private const int max_ticks = 512;

        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        [Resolved]
        private IBeatSyncProvider beatSync { get; set; } = null!;

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        [Resolved]
        private OsuColour colours { get; set; } = null!;

        [Resolved]
        private BindableBeatDivisor beatDivisor { get; set; } = null!;

        private Container timeline = null!;
        private WaveformBars waveform = null!;
        private Container tickLayer = null!;
        private Box zeroMarker = null!;

        private readonly List<Box> tickPool = [];

        private IReadOnlyList<BeatTimingLine> lines = Array.Empty<BeatTimingLine>();

        private double visibleRangeMs = default_visible_ms;
        private double windowStart;
        private double dragTimeMs;
        private double dragAnchorTimeMs;
        private float dragAnchorX;
        private bool dragging;

        /// <summary>拖动开始前是否在播放：官方在拖动时 Stop()，松手后才恢复。</summary>
        private bool resumeAfterDrag;

        /// <summary>拖动时以指针位置为准（不跟随播放时间），否则画面会跟不上拖动。</summary>
        private double effectiveTimeMs => dragging ? dragTimeMs : player.CurrentTimeMs.Value;

        public bool IsOpen => State.Value == Visibility.Visible;

        public TimingTimeline()
        {
            Anchor = Anchor.TopLeft;
            Origin = Anchor.TopLeft;
            RelativeSizeAxes = Axes.X;
            Height = HEIGHT;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            InternalChild = new GridContainer
            {
                RelativeSizeAxes = Axes.Both,
                ColumnDimensions = new[]
                {
                    new Dimension(),
                    new Dimension(GridSizeMode.Absolute, zoom_column_width),
                    new Dimension(GridSizeMode.Absolute, divisor_column_width),
                },
                RowDimensions = new[] { new Dimension(GridSizeMode.Absolute, HEIGHT) },
                Content = new[]
                {
                    new Drawable[]
                    {
                        timeline = new Container
                        {
                            RelativeSizeAxes = Axes.Both,
                            Masking = true,
                            Children = new Drawable[]
                            {
                                new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Colour = colourProvider.Background5,
                                },
                                waveform = new WaveformBars
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    // 强调色保持项目的粉，但整体压到官方 EditorWaveformOpacity（0.25）那种暗度，
                                    // 否则整条会变成一块高亮色块，盖住拍线。
                                    BarColour = colourProvider.Colour1,
                                    Alpha = 0.3f,
                                },
                                tickLayer = new Container
                                {
                                    RelativeSizeAxes = Axes.Both,
                                },
                                // 官方 timeline 的零刻度线（歌曲 0ms 位置）。
                                zeroMarker = new Box
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.Centre,
                                    RelativeSizeAxes = Axes.Y,
                                    Width = TimelineTickDisplay.TICK_WIDTH / 2,
                                    Colour = colourProvider.Background1,
                                },
                                new CentreMarker
                                {
                                    Anchor = Anchor.TopCentre,
                                    Origin = Anchor.TopCentre,
                                    Width = 8,
                                    TriangleHeightRatio = 0.8f,
                                    Colour = colourProvider.Colour2,
                                },
                            },
                        },
                        new Container
                        {
                            RelativeSizeAxes = Axes.Both,
                            Children = new Drawable[]
                            {
                                new Box
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    Colour = colourProvider.Background2,
                                },
                                new Container<TimelineButton>
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    RelativeSizeAxes = Axes.Both,
                                    Padding = new MarginPadding { Right = 10 },
                                    Children = new[]
                                    {
                                        new TimelineButton
                                        {
                                            RelativeSizeAxes = Axes.Both,
                                            Size = new Vector2(1, 0.5f),
                                            Icon = FontAwesome.Solid.SearchPlus,
                                            Action = () => adjustZoom(1),
                                        },
                                        new TimelineButton
                                        {
                                            Anchor = Anchor.BottomLeft,
                                            Origin = Anchor.BottomLeft,
                                            RelativeSizeAxes = Axes.Both,
                                            Size = new Vector2(1, 0.5f),
                                            Icon = FontAwesome.Solid.SearchMinus,
                                            Action = () => adjustZoom(-1),
                                        },
                                    },
                                },
                            },
                        },
                        // 官方 timeline 最右侧的节拍分数控件（刻度滑块 + ‹ 1/4 › + common）。
                        new BeatDivisorControl
                        {
                            RelativeSizeAxes = Axes.Both,
                        },
                    },
                },
            };
        }

        /// <summary>timing 编辑器把当前编辑的时间轴同步过来（红线的 BPM / 拍号决定拍线）。</summary>
        public void SetLines(IReadOnlyList<BeatTimingLine> timingLines) => lines = timingLines;

        protected override void PopIn() => this.FadeIn(200, Easing.OutQuint);

        protected override void PopOut() => this.FadeOut(160, Easing.OutQuint);

        private void adjustZoom(int direction)
        {
            const double factor = 1.4;

            visibleRangeMs = Math.Clamp(direction > 0 ? visibleRangeMs / factor : visibleRangeMs * factor,
                min_visible_ms, max_visible_ms);
        }

        protected override void Update()
        {
            base.Update();

            if (State.Value != Visibility.Visible)
                return;

            double trackLength = player.CurrentTrack?.Length ?? 0;

            if (trackLength <= 0)
            {
                waveform.Peaks = null;
                hideTicks(0);
                return;
            }

            double limit = Math.Max(-visibleRangeMs / 2, trackLength - visibleRangeMs / 2);

            windowStart = Math.Clamp(effectiveTimeMs - visibleRangeMs / 2, -visibleRangeMs / 2, limit);

            waveform.Peaks = ((MusicBeatSyncProvider)beatSync).Waveform.Value;

            // 与官方一致：波形整体后移 WAVEFORM_VISUAL_OFFSET（20ms），抵消音频延迟。
            waveform.StartMs = windowStart + waveform_visual_offset;
            waveform.DurationMs = visibleRangeMs;

            updateZeroMarker();
            updateTicks(trackLength);
        }

        private void updateZeroMarker()
        {
            float width = timeline.DrawWidth;

            if (width <= 0)
            {
                zeroMarker.Alpha = 0;
                return;
            }

            float x = (float)((0 - windowStart) / visibleRangeMs * width);

            zeroMarker.X = x;
            zeroMarker.Alpha = x < 0 || x > width ? 0 : 1;
        }

        private void updateTicks(double trackLength)
        {
            float width = timeline.DrawWidth;

            if (width <= 0)
            {
                hideTicks(0);
                return;
            }

            int divisor = beatDivisor.Value;
            double windowEnd = windowStart + visibleRangeMs;

            List<BeatTimingLine> tempos = lines
                                          .Where(l => l.Uninherited && l.BeatLengthMs > 0)
                                          .OrderBy(l => l.TimeMs)
                                          .ToList();

            int used = 0;

            for (int i = 0; i < tempos.Count && used < max_ticks; i++)
            {
                BeatTimingLine tempo = tempos[i];
                double until = i + 1 < tempos.Count ? tempos[i + 1].TimeMs : trackLength;
                double step = tempo.BeatLengthMs / divisor;

                if (step <= 0)
                    continue;

                long firstBeat = (long)Math.Floor((windowStart - tempo.TimeMs) / step);

                if (firstBeat < 0)
                    firstBeat = 0;

                for (long beat = firstBeat; used < max_ticks; beat++)
                {
                    double time = tempo.TimeMs + beat * step;

                    if (time > windowEnd || time >= until)
                        break;

                    if (time < windowStart)
                        continue;

                    int indexInBar = (int)(beat % (Math.Max(1, tempo.Meter) * divisor));
                    int subDivisor = BindableBeatDivisor.GetDivisorForBeatIndex((int)beat, divisor);

                    Vector2 size = indexInBar == 0
                        ? new Vector2(1.3f, 1)
                        : BindableBeatDivisor.GetSize(subDivisor);

                    Box tick = getTick(used++);
                    tick.X = (float)((time - windowStart) / visibleRangeMs * width);
                    tick.Width = TimelineTickDisplay.TICK_WIDTH * size.X;
                    tick.Height = size.Y;
                    tick.Colour = BindableBeatDivisor.GetColourFor(subDivisor, colours);
                    tick.Alpha = 1;
                }
            }

            hideTicks(used);
        }

        private void hideTicks(int fromIndex)
        {
            for (int i = fromIndex; i < tickPool.Count; i++)
                tickPool[i].Alpha = 0;
        }

        private Box getTick(int index)
        {
            while (tickPool.Count <= index)
            {
                var tick = new Box
                {
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.Centre,
                    RelativeSizeAxes = Axes.Y,
                };

                tickPool.Add(tick);
                tickLayer.Add(tick);
            }

            return tickPool[index];
        }

        private double timeAt(float localX)
        {
            double trackLength = player.CurrentTrack?.Length ?? 0;

            if (timeline.DrawWidth <= 0 || trackLength <= 0)
                return 0;

            return Math.Clamp(windowStart + localX / timeline.DrawWidth * visibleRangeMs, 0, trackLength);
        }

        protected override bool OnMouseDown(MouseDownEvent e)
        {
            if (State.Value != Visibility.Visible)
                return false;

            // 右侧放大/节拍分数栏的空白也要吞掉，否则会穿透到「点击抽屉外」的收起层。
            if (e.Button != MouseButton.Left)
                return true;

            float x = timeline.ToLocalSpace(e.ScreenSpaceMousePosition).X;

            if (x < 0 || x > timeline.DrawWidth)
                return true;

            dragging = true;
            beginDrag(x);

            return true;
        }

        protected override bool OnDragStart(DragStartEvent e)
        {
            if (!dragging)
                return false;

            updateDrag(timeline.ToLocalSpace(e.ScreenSpaceMousePosition).X);
            return true;
        }

        protected override void OnDrag(DragEvent e)
        {
            if (dragging)
                updateDrag(timeline.ToLocalSpace(e.ScreenSpaceMousePosition).X);
        }

        protected override void OnDragEnd(DragEndEvent e)
        {
            if (!dragging)
                return;

            updateDrag(timeline.ToLocalSpace(e.ScreenSpaceMousePosition).X);
            endDrag();
        }

        protected override bool OnMouseMove(MouseMoveEvent e)
        {
            if (!dragging)
                return base.OnMouseMove(e);

            updateDrag(timeline.ToLocalSpace(e.ScreenSpaceMousePosition).X);
            return true;
        }

        protected override void OnMouseUp(MouseUpEvent e)
        {
            endDrag();
            base.OnMouseUp(e);
        }

        /// <summary>
        /// 按下时记下「指针位置 ↔ 时间」的锚点。拖动过程中窗口跟着 <see cref="dragTimeMs"/> 居中滚动，
        /// 所以不能用绝对映射（会每帧自我推进），改用相对锚点：指针移动多少像素就移动多少内容。
        ///
        /// 与官方 <c>Timeline</c> 一致的行为：拖动开始时先停住播放（官方是 <c>editorClock.Stop()</c>），
        /// 拖动只负责滚视图 + 把视图中心的时间同步给音频，松手后若原本在播放才恢复。
        /// </summary>
        private void beginDrag(float localX)
        {
            dragAnchorX = localX;
            dragAnchorTimeMs = timeAt(localX);
            dragTimeMs = dragAnchorTimeMs;

            resumeAfterDrag = player.IsPlaying.Value;

            if (resumeAfterDrag)
                player.TogglePlay();

            player.Seek(dragTimeMs);
        }

        private void endDrag()
        {
            if (!dragging)
                return;

            dragging = false;

            if (resumeAfterDrag)
            {
                resumeAfterDrag = false;
                player.TogglePlay();
            }
        }

        private void updateDrag(float localX)
        {
            float width = timeline.DrawWidth;
            double length = player.CurrentTrack?.Length ?? 0;

            if (width <= 0 || length <= 0)
                return;

            // 像抓住频谱拖动一样：指针向右 = 时间轴往回走（内容跟着手往右跑）。
            dragTimeMs = Math.Clamp(dragAnchorTimeMs - (localX - dragAnchorX) / width * visibleRangeMs, 0, length);

            if (Math.Abs(dragTimeMs - player.CurrentTimeMs.Value) > 0.5)
                player.Seek(dragTimeMs);
        }

        protected override bool OnScroll(ScrollEvent e)
        {
            if (State.Value != Visibility.Visible)
                return false;

            adjustZoom(e.ScrollDelta.Y > 0 ? 1 : -1);
            return true;
        }

        protected override bool OnClick(ClickEvent e) => State.Value == Visibility.Visible;
    }
}
