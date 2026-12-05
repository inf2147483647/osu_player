using osu.Framework;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using Newtonsoft.Json.Linq;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Input.Bindings;
using osu.Game.Overlays;
using osu.Game.Overlays.Dialog;
using osuTK;
using osuTK.Graphics;
using OsuPlayer.Game.Graphics;
using OsuPlayer.Game.Logging;
using OsuPlayer.Game.Music;
using OsuPlayer.Game.Music.BeatSync.Onnx;
using OsuPlayer.Game.Music.Recognition;
using OsuPlayer.Game.Net;

namespace OsuPlayer.Game.Screens.Components
{
    /// <summary>
    /// Slide-in panel under the top navigation, hosting all list/account views of the app.
    /// One instance, retargeted via <see cref="Show"/> / <see cref="HidePanel"/>.
    /// </summary>
    public partial class SidePanel : Container, IKeyBindingHandler<GlobalAction>
    {
        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        /// <summary>框架级设置（帧率上限等），搬自 FemboyTest 的「图形」分区。</summary>
        [Resolved]
        private FrameworkConfigManager frameworkConfig { get; set; } = null!;

        /// <summary>音频管理器：输出设备、主音量与音效音量（与 osu! 的音频设置同一套接口）。</summary>
        [Resolved]
        private AudioManager audio { get; set; } = null!;

        /// <summary>
        /// osu! 本体的配置项。背景暗化、星星喷泉、菜单光标等设置直接复用官方键位与存储，
        /// 交互语义与 osu! 的设置面板完全一致。
        /// </summary>
        [Resolved]
        private OsuConfigManager config { get; set; } = null!;

        private const float panel_width = 400;

        /// <summary>Left + right margin of the header/content flow inside the panel.</summary>
        private const float header_padding = 18 + 12;

        /// <summary>Space kept clear on the right of the title for the 关闭 button and on the left for the 返回 button.</summary>
        private const float title_close_reserve = 62;
        private const float title_back_reserve = 66;

        /// <summary>左上角大头针按钮占掉的宽度（28 图标 + 左右各 6 留白），标题整体右移这么多。</summary>
        private const float pin_reserve = 40;

        /// <summary>Title width budget, so long playlist names truncate instead of running under the header buttons.</summary>
        private const float title_max_width = panel_width - header_padding - title_close_reserve - pin_reserve;
        private const float title_max_width_with_back = title_max_width - title_back_reserve;

        private SpriteText titleText = null!;
        private UiTextButton backButton = null!;
        private DrawerPinButton pinButton = null!;
        private Container contentHost = null!;
        private OsuTextBox searchBox = null!;

        [Resolved]
        private IDialogOverlay dialogOverlay { get; set; } = null!;

        /// <summary>本地/历史页的多选状态；离开页面时重置。</summary>
        private bool selectionMode;
        private readonly HashSet<string> selectedKeys = new(StringComparer.OrdinalIgnoreCase);
        private UiTextButton? deleteSelectedButton;

        /// <summary>多选工具栏的「全选 / 取消全选」按钮，选中状态变化时同步文案。</summary>
        private UiTextButton? selectAllButton;

        private static readonly Color4 danger_colour = new(236, 74, 74, 255);

        /// <summary>The top-level panel kind currently shown; used to restore its title after going back.</summary>
        private PanelKind currentKind;

        /// <summary>When non-null, a secondary page is open and this rebuilds its parent page.</summary>
        private Action? backAction;

        private ScheduledDelegate? qrPollDelegate;

        /// <summary>登录方式切换按钮的两种底色：选中的是播放器的粉色，其余压暗。</summary>
        private static readonly Color4 tab_active_colour = new Color4(255, 102, 171, 255);
        private static readonly Color4 tab_idle_colour = new Color4(58, 58, 72, 255);
        private string? qrKey;

        private IReadOnlyList<SongInfo> currentList = Array.Empty<SongInfo>();

        /// <summary>
        /// 内容版本号：每次重建面板内容或切换子页面时递增。
        /// 异步加载返回时版本已变化，说明用户已离开该页面，结果必须丢弃，
        /// 否则会把当前页面的内容覆盖成上一次请求的列表。
        /// </summary>
        private int contentVersion;

        [BackgroundDependencyLoader]
        private void load()
        {
            Anchor = Anchor.TopLeft;
            Origin = Anchor.TopLeft;
            Y = UiLayout.TopBarHeight;
            Width = panel_width;
            Height = 768 - UiLayout.TopBarHeight;
            X = -panel_width - 10;
            Alpha = 0;

            InternalChild = new Container
            {
                RelativeSizeAxes = Axes.Both,
                Masking = true,
                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = new Color4(20, 20, 28, 242),
                    },
                    new Box
                    {
                        Anchor = Anchor.TopRight,
                        Origin = Anchor.TopLeft,
                        Width = 2,
                        RelativeSizeAxes = Axes.Y,
                        Colour = new Color4(70, 70, 92, 255),
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.Both,
                        Direction = FillDirection.Vertical,
                        Padding = new MarginPadding { Top = 16, Bottom = 12, Left = 18, Right = 12 },
                        Spacing = new Vector2(0, 12),
                        Children = new Drawable[]
                        {
                            new Container
                            {
                                RelativeSizeAxes = Axes.X,
                                AutoSizeAxes = Axes.Y,
                                Children = new Drawable[]
                                {
                                    // 左上角大头针：点亮后点击面板外不关闭。
                                    pinButton = new DrawerPinButton
                                    {
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                    },
                                    backButton = new UiTextButton("返回", goBack, 18)
                                    {
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                        X = pin_reserve - 56,
                                        Alpha = 0,
                                    },
                                    titleText = new TruncatingTitle
                                    {
                                        Anchor = Anchor.CentreLeft,
                                        Origin = Anchor.CentreLeft,
                                        X = pin_reserve,
                                        Font = OsuFont.GetFont(size: 26, weight: FontWeight.Bold),
                                        Text = "搜索",
                                        MaxWidth = title_max_width,
                                        Truncate = true,
                                    },
                                    new UiTextButton("关闭", HidePanel, 18)
                                    {
                                        Anchor = Anchor.CentreRight,
                                        Origin = Anchor.CentreRight,
                                    },
                                },
                            },
                            new OsuScrollContainer
                            {
                                RelativeSizeAxes = Axes.Both,
                                ScrollbarOverlapsContent = false,
                                Child = contentHost = new Container
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    // 30px trailing space: works around an upstream ScrollContainer
                                    // clipping/scroll-extent issue at the end of scrolled content.
                                    Padding = new MarginPadding { Right = 8, Bottom = 30 },
                                },
                            },
                        },
                    },
                },
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            // 拖拽 / 文件对话框 / timing 导入都会改动本地库；面板开着时立即重绘，避免看到旧列表。
            player.LocalTracks.BindCollectionChanged((_, _) =>
            {
                if (currentKind == PanelKind.Local && Alpha > 0)
                    Scheduler.AddOnce(buildLocal);
            });
        }

        /// <summary>
        /// 设计稿是 16:9（画布 1366×768），但窗口比例不同时画布会被拉得更长/更宽：
        /// 面板必须跟着铺满顶栏以下的全部高度，否则列表底部会留出一截背景（看起来"被截短"）。
        /// </summary>
        protected override void Update()
        {
            base.Update();

            if (Parent is not null)
                Height = Math.Max(0, Parent.ChildSize.Y - Y);
        }

        public void Show(PanelKind kind)
        {
            currentKind = kind;
            AppLog.Ui.Add($"打开面板：{kind}", LogLevel.Important);
            stopQrPolling();
            clearNavigation(false);

            this.FadeIn(220, Easing.OutQuint)
                .MoveToX(0, 280, Easing.OutQuint);

            buildContent(kind);
        }

        // -------- Secondary-page navigation --------

        private void pushNavigation(string title, Action back)
        {
            contentVersion++;
            titleText.Text = title;
            titleText.MaxWidth = title_max_width_with_back;
            backAction = back;

            backButton.FadeIn(160);
            backButton.MoveToX(pin_reserve, 240, Easing.OutQuint);
            titleText.MoveToX(pin_reserve + 60, 240, Easing.OutQuint);
        }

        private void clearNavigation(bool animate = true)
        {
            backAction = null;
            titleText.Text = titleFor(currentKind);
            titleText.MaxWidth = title_max_width;

            if (!animate)
            {
                backButton.Alpha = 0;
                backButton.X = pin_reserve - 56;
                titleText.X = pin_reserve;
                return;
            }

            backButton.FadeOut(160);
            backButton.MoveToX(pin_reserve - 56, 240, Easing.OutQuint);
            titleText.MoveToX(pin_reserve, 240, Easing.OutQuint);
        }

        private void goBack()
        {
            var back = backAction;
            if (back == null)
                return;

            AppLog.Ui.Add("返回上一级页面", LogLevel.Important);
            contentVersion++;
            clearNavigation();
            back.Invoke();
        }

        public bool OnPressed(KeyBindingPressEvent<GlobalAction> e)
        {
            if (e.Action != GlobalAction.Back || Alpha == 0)
                return false;

            if (backAction != null)
                goBack();
            else
                HidePanel();

            return true;
        }

        public void OnReleased(KeyBindingReleaseEvent<GlobalAction> e)
        {
        }

        public void HidePanel()
        {
            AppLog.Ui.Add("关闭侧滑面板");
            stopQrPolling();
            this.FadeOut(220, Easing.OutQuint)
                .MoveToX(-panel_width - 10, 280, Easing.OutQuint);
        }

        /// <summary>面板是否处于打开状态（MainScreen 据此决定点击面板外要不要收起）。</summary>
        public bool IsOpen => Alpha > 0;

        /// <summary>左上角大头针：点亮后点击面板外的部分不会关闭面板。</summary>
        public bool Pinned => pinButton.Pinned;

        /// <summary>
        /// 面板本体要吃掉落在自己身上的点击：位置输入是「从最上层往后遍历」的队列，
        /// 面板不处理时会继续传给下层（即外部的点击层 / 圆饼等），看起来就是空白处穿透。
        /// </summary>
        protected override bool OnClick(ClickEvent e) => IsOpen;

        private static string titleFor(PanelKind kind) => kind switch
        {
            PanelKind.Local => "本地音乐",
            PanelKind.Search => "搜索",
            PanelKind.Recommend => "推荐",
            PanelKind.Ranking => "排行榜",
            PanelKind.PersonalFm => "私人 FM",
            PanelKind.Liked => "我的喜欢",
            PanelKind.History => "播放历史",
            PanelKind.Playlists => "歌单广场",
            PanelKind.BlindBox => "音乐盲盒",
            PanelKind.Queue => "播放队列",
            PanelKind.Recognition => "听歌识曲",
            PanelKind.LyricsSearch => "在线歌词",
            PanelKind.Account => "账号",
            PanelKind.Settings => "设置",
            PanelKind.Notifications => "通知",
            PanelKind.Comments => "评论",
            _ => "面板",
        };

        private void buildContent(PanelKind kind)
        {
            contentVersion++;
            contentHost.Clear();
            selectionMode = false;
            selectedKeys.Clear();
            deleteSelectedButton = null;
            selectAllButton = null;
            // 离开通知/评论面板时不再需要它们的刷新回调，避免面板换了还在重建旧内容。
            detachNotificationRefresh();
            detachCommentsRefresh();

            switch (kind)
            {
                case PanelKind.Local:
                    buildLocal();
                    break;

                case PanelKind.Search:
                    buildSearch();
                    break;

                case PanelKind.Recommend:
                    buildRecommend();
                    break;

                case PanelKind.Ranking:
                    buildRanking();
                    break;

                case PanelKind.PersonalFm:
                    loadSongList(() => player.GetPersonalFmAsync());
                    break;

                case PanelKind.Liked:
                    // 先显示当前列表（未登录时就是本地收藏），再从账号「我喜欢」歌单同步一次。
                    showSongs(player.Liked.ToList());
                    _ = player.RefreshLikedAsync(force: true, onUpdated: songs =>
                    {
                        if (currentKind == PanelKind.Liked)
                            showSongs(songs);
                    });
                    break;

                case PanelKind.History:
                    buildHistory();
                    break;

                case PanelKind.Playlists:
                    buildPlaylists();
                    break;

                case PanelKind.BlindBox:
                    buildBlindBox();
                    break;

                case PanelKind.Recognition:
                    buildRecognition();
                    break;

                case PanelKind.Queue:
                    showSongs(player.Queue.ToList());
                    break;

                case PanelKind.LyricsSearch:
                    buildLyricsSearch();
                    break;

                case PanelKind.Account:
                    buildAccount();
                    break;

                case PanelKind.Settings:
                    buildSettings();
                    break;

                case PanelKind.Notifications:
                    // 打开即视为已读（与 osu! 的通知覆盖层一致）；列表本身保留全部历史。
                    NotificationCenter.MarkAllRead();
                    attachNotificationRefresh();
                    renderNotifications();
                    break;

                case PanelKind.Comments:
                    buildComments();
                    break;

                default:
                    setPlaceholder("设置项即将上线。");
                    break;
            }
        }

        // -------- 推荐（仅手动刷新） --------

        /// <summary>
        /// 推荐页：进入时只显示上一次的缓存，**不自动请求**；只有点「刷新推荐」才会重新拉取。
        /// 酷狗单次只回约 8 首，所以一次刷新连续请求 7 批（约 50 首）：每批到达就追加到列表末尾，
        /// 失败的批次跳过，已上屏的行顺序保持不变。
        /// </summary>
        private void buildRecommend()
        {
            var status = new SpriteText
            {
                Font = OsuFont.GetFont(size: 16),
                Colour = Color4.Gray,
            };

            var refreshButton = new UiTextButton("刷新推荐", null, 18);

            var header = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
                Children = new Drawable[] { refreshButton, status },
            };

            var flow = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
            };

            // shown = 缓存 + 刷新过程中陆续到达的批次；行只往末尾追加，不重排。
            var shown = new List<SongInfo>(player.CachedRecommend ?? Array.Empty<SongInfo>());
            currentList = shown;

            contentHost.Clear();
            flow.Add(header);
            contentHost.Add(flow);

            int version = contentVersion;
            int rendered = 0;
            // 每次刷新自增；旧的逐帧追加任务发现 token 变了就停手，避免往新列表里掺旧行。
            int appendToken = 0;

            status.Text = shown.Count > 0
                ? $"共 {shown.Count} 首 · 仅手动刷新（进入本页不会重新获取）"
                : "尚未加载，点「刷新推荐」获取。";

            appendPending();

            refreshButton.Action = () => _ = refreshAsync();

            // 逐帧把还没上屏的行追加到末尾：刷新分多批到达，任何时候界面都保持可交互。
            void appendPending()
            {
                int token = appendToken;
                int end = Math.Min(rendered + 12, shown.Count);

                for (; rendered < end; rendered++)
                {
                    int index = rendered;
                    flow.Add(new SongRow(player, shown[index])
                    {
                        Action = () => _ = player.PlayAtAsync(shown, index),
                    });
                }

                if (rendered < shown.Count)
                {
                    Scheduler.AddDelayed(() =>
                    {
                        if (token == appendToken && version == contentVersion)
                            appendPending();
                    }, 0);
                }
            }

            async Task refreshAsync()
            {
                refreshButton.Enabled.Value = false;
                status.Text = "正在刷新…（每批约 8 首，共 7 批）";

                // 新的一轮刷新：移除旧行（保留表头），新结果按到达顺序重新从末尾追加。
                flow.RemoveAll(d => d != header, true);
                shown.Clear();
                rendered = 0;
                appendToken++;

                try
                {
                    IReadOnlyList<SongInfo> result = await player.RefreshRecommendAsync(onBatch: batch =>
                    {
                        if (version != contentVersion)
                            return;

                        // 每批到达只做「追加」：先同步 shown，再由 appendPending 往 flow 末尾加行。
                        shown.Clear();
                        shown.AddRange(batch);
                        status.Text = $"已获取 {shown.Count} 首…";
                        appendPending();
                    });

                    if (version != contentVersion)
                        return;

                    status.Text = result.Count > 0
                        ? $"共 {result.Count} 首 · 仅手动刷新（进入本页不会重新获取）"
                        : "刷新失败：本次全部请求均未成功，点「刷新推荐」重试。";

                    AppLog.Ui.Add($"推荐刷新：{result.Count} 首", LogLevel.Important);
                    player.PrewarmList(result);
                }
                catch (Exception e)
                {
                    AppLog.Ui.Add($"推荐刷新失败：{e.Message}", LogLevel.Error, e);

                    if (version == contentVersion)
                        status.Text = $"刷新失败：{e.Message}";
                }
                finally
                {
                    refreshButton.Enabled.Value = true;
                }
            }
        }

        // -------- 音乐盲盒 --------

        /// <summary>
        /// 盲盒页：一个「抽取音乐」按钮 + 抽取状态 + 抽中曲目。抽取、跳过付费曲目等逻辑都在
        /// <see cref="MusicPlayer.DrawBlindBoxSongAsync"/> 里，这里只负责展示进度与结果。
        /// </summary>
        private void buildBlindBox()
        {
            int version = contentVersion;

            contentHost.Clear();

            var drawButton = new UiTextButton("抽取音乐", null, 26);

            var status = new SpriteText
            {
                Font = OsuFont.GetFont(size: 18),
                Colour = new Color4(225, 225, 235, 255),
                Text = "点「抽取音乐」，随机播放一首歌。",
            };

            var skipped = new SpriteText
            {
                Font = OsuFont.GetFont(size: 15),
                Colour = Color4.Gray,
            };

            var hint = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 15))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            hint.AddText("每次从当前平台（酷狗 / 网易云）的关键词检索、首页刷歌、榜单、歌单广场里等概率挑一个入口，"
                         + "再在其中随机翻页取样。付费且未购买、或会员专享而账号无权益的曲目会自动跳过，继续抽下一首 —— 所以可能连续跳过好几首。",
                t => t.Colour = Color4.Gray);

            var resultHost = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 8),
            };

            contentHost.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 14),
                Children = new Drawable[] { drawButton, status, skipped, hint, resultHost },
            });

            drawButton.Action = () => _ = drawAsync();

            async Task drawAsync()
            {
                drawButton.Enabled.Value = false;
                resultHost.Clear();
                skipped.Text = string.Empty;
                status.Text = "正在从曲库随机抽取…";

                try
                {
                    MusicPlayer.BlindBoxResult? result = await player.DrawBlindBoxSongAsync(text =>
                        Scheduler.Add(() =>
                        {
                            if (version == contentVersion)
                                status.Text = text;
                        }));

                    // 抽取期间用户已经离开本页：结果照常播放（抽取本身已经下发），但不再改这一页的界面。
                    if (version != contentVersion)
                        return;

                    if (result is null)
                    {
                        status.Text = "连续多批都没找到可播放的曲目，稍后再试一次吧。";
                        return;
                    }

                    status.Text = $"抽中了《{result.Song.Name}》，正在播放。";

                    if (result.Skipped > 0)
                        skipped.Text = $"已跳过 {result.Skipped} 首付费 / 会员专享的曲目";

                    resultHost.Add(new SongRow(player, result.Song)
                    {
                        Action = () => _ = player.PlayAtAsync([result.Song], 0),
                    });

                    AppLog.Ui.Add($"音乐盲盒抽中：《{result.Song.Name}》- {result.Song.Artist}", LogLevel.Important);
                }
                catch (Exception e)
                {
                    AppLog.Ui.Add($"音乐盲盒抽取失败：{e.Message}", LogLevel.Error, e);

                    if (version == contentVersion)
                        status.Text = $"抽取失败：{e.Message}";
                }
                finally
                {
                    if (version == contentVersion)
                        drawButton.Enabled.Value = true;
                }
            }
        }

        // -------- 听歌识曲 --------

        /// <summary>
        /// 听歌识曲页：麦克风 / 上传音频（自动截取前 10 秒）/ 录制电脑正在播放的声音（WASAPI 回环）。
        /// 三种取样都由 <see cref="AudioCapture"/> 统一转成 8kHz 单声道 16bit PCM，
        /// 再交给酷狗指纹接口比对；结果按相似度排序，点一下直接播放。
        /// </summary>
        private void buildRecognition()
        {
            int version = contentVersion;
            bool busy = false;

            contentHost.Clear();

            var micButton = new UiTextButton("麦克风", null, 16);
            var fileButton = new UiTextButton("上传音频", null, 16);
            var systemButton = new UiTextButton("电脑声音", null, 16);

            var status = new SpriteText
            {
                Font = OsuFont.GetFont(size: 18),
                Colour = new Color4(225, 225, 235, 255),
                Text = "选一种方式取样，10 秒内就能认出这首歌。",
            };

            var hint = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 15))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            hint.AddText("「麦克风」录外放 / 现场的声音，「电脑声音」直接抓系统回放（不需要开立体声混音），"
                         + "「上传音频」取文件开头 10 秒。三种方式都截成 10 秒、8kHz 单声道后再比对。", t => t.Colour = Color4.Gray);

            var resultHost = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 8),
            };

            contentHost.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 12),
                Children = new Drawable[]
                {
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(10, 0),
                        Children = new Drawable[] { micButton, fileButton, systemButton },
                    },
                    status,
                    hint,
                    resultHost,
                },
            });

            micButton.Action = () => _ = runAsync("正在用麦克风录音（10 秒）…",
                () => AudioCapture.RecordMicrophoneAsync(AudioCapture.RecognitionDuration));

            systemButton.Action = () => _ = runAsync("正在采集电脑正在播放的声音（10 秒）…",
                () => AudioCapture.RecordSystemAudioAsync(AudioCapture.RecognitionDuration));

            fileButton.Action = () => _ = pickAsync();

            async Task pickAsync()
            {
                if (busy)
                    return;

                string[] paths;

                try
                {
                    // 原生对话框会阻塞到用户选完，必须挪到后台线程。
                    paths = await Task.Run(() => FilePicker.PickMediaFiles("选择要识别的音频"));
                }
                catch (Exception e)
                {
                    AppLog.Ui.Add($"打开文件对话框失败：{e.Message}", LogLevel.Error, e);
                    return;
                }

                if (paths.Length == 0)
                    return;

                await runAsync($"正在读取《{Path.GetFileName(paths[0])}》的前 10 秒…",
                    () => Task.FromResult(AudioCapture.ReadFileHead(paths[0], AudioCapture.RecognitionDuration)));
            }

            async Task runAsync(string progress, Func<Task<byte[]>> capture)
            {
                if (busy)
                    return;

                busy = true;
                setEnabled(false);
                resultHost.Clear();
                status.Text = progress;

                try
                {
                    byte[] pcm = await capture();

                    if (version != contentVersion)
                        return;

                    status.Text = $"取样完成（{pcm.Length / 16000.0:0.#} 秒），正在识别…";

                    IReadOnlyList<SongInfo> matches = await player.RecogniseAsync(pcm);

                    if (version != contentVersion)
                        return;

                    if (matches.Count == 0)
                    {
                        status.Text = "没认出来。换个安静点的环境，或者把音量调大一点再试。";
                        return;
                    }

                    status.Text = $"认出 {matches.Count} 首，最像的是《{matches[0].Name}》。点结果直接播放。";

                    for (int i = 0; i < matches.Count; i++)
                    {
                        int index = i;

                        resultHost.Add(new SongRow(player, matches[index])
                        {
                            Action = () => _ = player.PlayAtAsync(matches, index),
                        });
                    }
                }
                catch (Exception e)
                {
                    AppLog.Ui.Add($"听歌识曲失败：{e.Message}", LogLevel.Error, e);

                    if (version == contentVersion)
                        status.Text = $"识别失败：{e.Message}";
                }
                finally
                {
                    busy = false;

                    if (version == contentVersion)
                        setEnabled(true);
                }
            }

            void setEnabled(bool enabled)
            {
                micButton.Enabled.Value = enabled;
                fileButton.Enabled.Value = enabled;
                systemButton.Enabled.Value = enabled;
            }
        }

        // -------- 设置 --------

        /// <summary>
        /// 设置页。分组沿用 osu! 官方设置的分区顺序（音频 / 图形 / 界面），
        /// 后面再接本应用特有的「节拍分析」与「调试」。
        /// 其中音频音量、输出设备、帧率与线程、光标、背景暗化、星星喷泉都直接绑定
        /// osu!/框架的配置键，与官方设置项同名同义、共用同一份存储。
        /// </summary>
        private void buildSettings()
        {
            contentHost.Clear();

            var downloadButton = new UiTextButton("下载模型", null, 17);

            var statusText = new SpriteText
            {
                Font = OsuFont.GetFont(size: 17),
                Colour = Color4.LightGray,
            };

            // kiai 高潮检测模型（302 张谱面真值训练的小模型，随程序/APPDATA 提供，无需下载）。
            var kiaiStatusText = new SpriteText
            {
                Font = OsuFont.GetFont(size: 17),
                Colour = Color4.LightGray,
            };

            // 全局 BPM 层级模型（Ballroom 698 首真值训练，同样随程序提供）。
            var bpmStatusText = new SpriteText
            {
                Font = OsuFont.GetFont(size: 17),
                Colour = Color4.LightGray,
            };

            var hint = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 15))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            hint.AddText("原生：纯 C# 频谱分析，离线可用，无需额外文件。\n"
                         + "ONNX：Beat This! 节拍模型，与频谱通量方法相互独立，通常更准；"
                         + "分析更慢，且未下载模型时会自动回退到原生结果。", t => t.Colour = Color4.Gray);

            var debugHint = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 15))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            debugHint.AddText("开启后进入「超级诊断模式」：全量日志 + osu! 原生性能叠加层（input / update / audio / draw "
                              + "四线程帧率与帧时间曲线）+ 每 2 秒把线程/GC 快照写进 performance.log。排查卡顿时开启。",
                t => t.Colour = Color4.Gray);

            downloadButton.Action = () =>
            {
                downloadButton.Enabled.Value = false;
                statusText.Text = "正在下载模型…";

                // 进度回调在线程池线程上触发，落到界面必须回到更新线程。
                var progress = new Progress<double>(p => Schedule(() => statusText.Text = $"正在下载模型… {p * 100:0}%"));

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await BeatThisAssets.DownloadAsync(progress).ConfigureAwait(false);
                        Schedule(refresh);
                    }
                    catch (Exception e)
                    {
                        AppLog.Beat.Add($"下载 Beat This! 模型失败：{e.Message}", LogLevel.Error, e);
                        Schedule(() =>
                        {
                            statusText.Text = $"下载失败：{e.Message}";
                            downloadButton.Enabled.Value = true;
                        });
                    }
                });
            };

            var children = new List<Drawable>();

            // -------- 音频（osu! 音频分区） --------
            children.Add(sectionHeader("音频"));

            var deviceItems = new List<string> { string.Empty };
            deviceItems.AddRange(audio.AudioDeviceNames);

            // 当前选中的设备可能已经拔掉、不在枚举里：补进去，否则下拉框显示不出当前值。
            string preferredDevice = audio.AudioDevice.Value;
            if (deviceItems.All(d => d != preferredDevice))
                deviceItems.Add(preferredDevice);

            children.Add(new AudioDeviceDropdown
            {
                Caption = "输出设备",
                Items = deviceItems.Where(d => d is not null).Distinct().ToList(),
                Current = audio.AudioDevice,
            });

            // 音乐音量与底栏共用同一个 bindable：任何一处调整，另一处立即同步。
            var musicVolume = player.Volume.GetBoundCopy();
            musicVolume.MinValue = 0;
            musicVolume.MaxValue = 1;

            children.Add(new FormSliderBar<double>
            {
                Caption = "主音量",
                HintText = "音乐与界面音效的总音量",
                Current = audio.Volume,
                KeyboardStep = 0.01f,
                DisplayAsPercentage = true,
            });
            children.Add(new FormSliderBar<float>
            {
                Caption = "音乐音量",
                HintText = "音乐播放的音量，与底栏的音量按钮同步",
                Current = musicVolume,
                KeyboardStep = 0.01f,
                DisplayAsPercentage = true,
            });
            children.Add(new FormSliderBar<double>
            {
                Caption = "音效音量",
                HintText = "界面点击、星星喷泉等音效的音量，不影响音乐",
                Current = audio.VolumeSample,
                KeyboardStep = 0.01f,
                DisplayAsPercentage = true,
            });

            // -------- 播放（应用特有） --------
            children.Add(sectionHeader("播放"));

            children.Add(new ShuffleModeDropdown
            {
                Caption = "随机播放方式",
                HintText = "底栏播放模式切到「随机」时用哪一种挑歌：不重复 = 一轮内每首只播一次；"
                           + "真随机 = 每次独立抽取；公平两种按播放次数分配，随机优先人人有机会、均匀优先让播得最少的先播",
                Current = player.Shuffle,
            });

            // -------- 图形（osu! 图形分区） --------
            children.Add(sectionHeader("图形"));

            if (RuntimeInfo.IsDesktop)
            {
                children.Add(new WindowModeDropdown
                {
                    Caption = "窗口模式",
                    Current = frameworkConfig.GetBindable<WindowMode>(FrameworkSetting.WindowMode),
                });
            }

            children.Add(new FrameLimiterDropdown
            {
                Caption = "帧率上限",
                HintText = "限制渲染帧率：越高越流畅也越耗电，垂直同步可避免画面撕裂",
                Current = frameworkConfig.GetBindable<FrameSync>(FrameworkSetting.FrameSync),
            });

            if (RuntimeInfo.IsDesktop)
            {
                children.Add(new ThreadingModeDropdown
                {
                    Caption = "线程模式",
                    HintText = "多线程把输入 / 更新 / 音频 / 绘制分到不同线程，通常更流畅；切换后部分设置需重启生效",
                    Current = frameworkConfig.GetBindable<ExecutionMode>(FrameworkSetting.ExecutionMode),
                });
                children.Add(new FormCheckBox
                {
                    Caption = "全屏时失去焦点自动最小化",
                    Current = frameworkConfig.GetBindable<bool>(FrameworkSetting.MinimiseOnFocusLossInFullscreen),
                });
            }

            children.Add(new FormCheckBox
            {
                Caption = "显示帧率",
                HintText = "在窗口右下角显示 osu! 的帧率与帧时间计数器",
                Current = player.ShowFps,
            });
            children.Add(new FormSliderBar<double>
            {
                Caption = "背景暗化",
                HintText = "主界面封面背景的压暗程度（osu! 的 DimLevel 配置项）",
                Current = config.GetBindable<double>(OsuSetting.DimLevel),
                KeyboardStep = 0.01f,
                DisplayAsPercentage = true,
            });
            children.Add(new FormCheckBox
            {
                Caption = "星星喷泉",
                HintText = "kiai 段落在屏幕底部两侧喷出的星星（osu! 主菜单同款特效）",
                Current = config.GetBindable<bool>(OsuSetting.StarFountains),
            });
            children.Add(new CoverRotationDropdown
            {
                Caption = "封面旋转方式",
                HintText = "跟随歌词：歌词滚动多少角度，封面就转多少角度；匀速：封面按固定周期匀速自转",
                Current = player.CoverRotation,
            });

            if (RuntimeInfo.IsDesktop)
            {
                children.Add(new FormCheckBox
                {
                    Caption = "全屏特效",
                    HintText = "播放器最小化时在桌面上铺开两侧闪光与 kiai 星星喷泉。关闭后不再显示特效，但特效进程会保留（托盘图标与顶层效果窗口仍在）",
                    Current = player.FullscreenEffects,
                });
            }

            // -------- 界面（osu! 界面分区） --------
            children.Add(sectionHeader("界面"));

            children.Add(new FormCheckBox
            {
                Caption = "光标旋转",
                HintText = "拖动菜单光标时，光标跟着移动方向旋转",
                Current = config.GetBindable<bool>(OsuSetting.CursorRotation),
            });
            children.Add(new FormSliderBar<float>
            {
                Caption = "菜单光标大小",
                Current = config.GetBindable<float>(OsuSetting.MenuCursorSize),
                KeyboardStep = 0.01f,
                LabelFormat = v => $"{v:0.##}x",
            });
            // 界面缩放：只作用于界面层（顶栏 / 标题 / 底栏 / 侧栏等），圆饼与歌词扇形保持原尺寸。
            // 拖动过程中不即时应用（TransferValueOnCommit），否则被缩放的滑杆会随缩放移动，
            // 指针位置不断换算成更大的值，一次拖动就会直接冲到最大值。
            children.Add(new FormSliderBar<float>
            {
                Caption = "界面缩放",
                HintText = "顶栏、标题、底栏与侧栏等界面元素的缩放倍数；播放器圆饼（含歌词扇形）保持原尺寸",
                Current = player.UiScale,
                KeyboardStep = 0.05f,
                LabelFormat = v => $"{v:0.##}x",
                TransferValueOnCommit = true,
            });

            // -------- 联动（与其他桌面程序互通） --------
            children.Add(sectionHeader("联动"));

            children.Add(new FormCheckBox
            {
                Caption = "歌词同步到 ClassIsland",
                HintText = "把当前唱到的那句歌词推给 ClassIsland 的歌词前置插件 LycheeLib"
                           + "（LyricsIsland 协议，默认端口 50063），ClassIsland 上的歌词组件就会跟着显示本播放器的歌词。"
                           + "ClassIsland 没开时自动忽略，不影响播放",
                Current = player.ClassIslandLyrics,
            });

            // -------- 节拍分析（应用特有） --------
            children.Add(sectionHeader("节拍分析"));

            children.Add(new BpmModeDropdown
            {
                Caption = "BPM 检测模式",
                Current = player.BpmMode,
            });
            children.Add(hint);
            children.Add(statusText);
            children.Add(downloadButton);
            children.Add(subsectionHeader("高潮检测模型"));
            children.Add(kiaiStatusText);
            children.Add(subsectionHeader("BPM 层级模型"));
            children.Add(bpmStatusText);

            // -------- 调试（应用特有） --------
            children.Add(sectionHeader("调试"));

            children.Add(new FormCheckBox
            {
                Caption = "调试模式",
                Current = player.DebugMode,
            });
            children.Add(debugHint);

            contentHost.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 10),
                Children = children,
            });

            refresh();

            static Drawable sectionHeader(string text) => new SpriteText
            {
                Text = text,
                Font = OsuFont.GetFont(size: 22, weight: FontWeight.Bold),
                Margin = new MarginPadding { Top = 8 },
            };

            static Drawable subsectionHeader(string text) => new SpriteText
            {
                Text = text,
                Font = OsuFont.GetFont(size: 18, weight: FontWeight.Bold),
                Margin = new MarginPadding { Top = 6 },
            };

            void refresh()
            {
                downloadButton.Text = BeatThisAssets.IsReady ? "重新下载模型" : "下载模型（约 120MB）";
                downloadButton.Enabled.Value = true;

                statusText.Text = BeatThisAssets.IsReady
                    ? "模型已就绪。"
                    : "模型未下载：ONNX 模式会自动回退到原生结果。";

                kiaiStatusText.Text = KiaiAssets.IsReady
                    ? "kiai ML 模型已就绪（自动用于高潮检测）。"
                    : "kiai ML 模型未安装：使用能量 + chroma 启发式高潮检测。";

                bpmStatusText.Text = BpmMl.IsAvailable
                    ? BpmMl.Status
                    : "BPM 模型未安装：使用原生 BPM 估计。";
            }
        }

        // -------- Search --------

        private SpriteText? searchNotice;

        private void buildSearch()
        {
            // 返回上一级时这个页面会被重新构建，而 contentHost 里还留着搜索结果；
            // 不先清空的话搜索框/历史会叠在结果列表上面。
            contentHost.Clear();

            searchBox = new OsuTextBox
            {
                RelativeSizeAxes = Axes.X,
                PlaceholderText = "搜索歌曲、歌手，回车播放",
            };

            searchNotice = new SpriteText
            {
                Font = OsuFont.GetFont(size: 15),
                Colour = Color4.OrangeRed,
                Alpha = 0,
            };

            contentHost.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 10),
                Children = new Drawable[]
                {
                    new SpriteText
                    {
                        Font = OsuFont.GetFont(size: 15),
                        Colour = new Color4(150, 150, 160, 255),
                        Text = $"当前平台：{player.ActivePlatform.Value.DisplayName()}（在账号面板切换）",
                    },
                    searchBox,
                    searchNotice,
                    buildSearchHistory(),
                },
            });

            // 输入阶段就抹掉敏感词，避免它出现在输入框里；粘贴命中时同样处理。
            searchBox.Current.BindValueChanged(e =>
            {
                string text = e.NewValue ?? string.Empty;
                string filtered = stripBlockedTerms(text);

                if (!string.Equals(text, filtered, StringComparison.Ordinal))
                {
                    searchBox.Text = filtered;
                    showSearchNotice("该关键词已被拦截，请换个关键词。");
                    return;
                }

                if (searchNotice.Alpha > 0)
                    searchNotice.FadeOut(160);
            });

            searchBox.OnCommit += (_, _) => submitSearch(searchBox.Text);

            Schedule(() => GetContainingFocusManager()?.ChangeFocus(searchBox));
        }

        /// <summary>搜索栏下方的历史记录：点一条即可重新搜索。</summary>
        private Drawable buildSearchHistory()
        {
            var flow = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 4),
            };

            IReadOnlyList<string> history = player.SearchHistory;

            if (history.Count == 0)
            {
                flow.Add(new SpriteText
                {
                    Font = OsuFont.GetFont(size: 16),
                    Colour = new Color4(120, 120, 132, 255),
                    Text = "暂无搜索历史",
                });

                return flow;
            }

            flow.Add(new SpriteText
            {
                Font = OsuFont.GetFont(size: 16),
                Colour = new Color4(150, 150, 165, 255),
                Text = "搜索历史",
            });

            foreach (string keyword in history)
            {
                string captured = keyword;

                flow.Add(new OsuClickableContainer
                {
                    RelativeSizeAxes = Axes.X,
                    Height = 30,
                    Action = () =>
                    {
                        searchBox.Text = captured;
                        submitSearch(captured);
                    },
                    Child = new TruncatingSpriteText
                    {
                        Text = captured,
                        Font = OsuFont.GetFont(size: 18),
                        Colour = new Color4(210, 210, 220, 255),
                        RelativeSizeAxes = Axes.X,
                        Padding = new MarginPadding { Left = 2, Vertical = 4 },
                    },
                });
            }

            return flow;
        }

        private void submitSearch(string raw)
        {
            string keyword = raw.Trim();

            if (keyword.Length == 0)
                return;

            if (MusicPlayer.ContainsBlockedKeyword(keyword))
            {
                AppLog.Ui.Add($"搜索关键词被拦截：“{keyword}”", LogLevel.Important);
                showSearchNotice("该关键词已被拦截，请换个关键词。");
                return;
            }

            AppLog.Ui.Add($"提交搜索：“{keyword}”", LogLevel.Important);
            player.RecordSearch(keyword);
            pushNavigation($"搜索：{keyword}", buildSearch);
            loadSongList(() => player.SearchAsync(keyword));
        }

        private static string stripBlockedTerms(string text)
        {
            foreach (string term in MusicPlayer.BlockedKeywords)
                text = text.Replace(term, string.Empty, StringComparison.OrdinalIgnoreCase);

            return text;
        }

        private void showSearchNotice(string message)
        {
            if (searchNotice is null)
                return;

            searchNotice.Text = message;
            searchNotice.FadeIn(120);
        }

        // -------- 在线搜索歌词 --------

        /// <summary>
        /// 本地导入的音乐通常没有歌词。这里用「当前歌名」做关键词搜在线歌曲：
        /// **打开页面就直接搜一次**（不用先点输入框再回车），结果就地渲染在搜索框下方；
        /// 改关键词回车会重新搜。点选其中一首即把它的歌词、歌名、歌手和封面套用到当前曲目（不切换播放）。
        /// </summary>
        private void buildLyricsSearch()
        {
            SongInfo? current = player.CurrentSong.Value;

            if (current is null)
            {
                setPlaceholder("当前没有正在播放的曲目。");
                return;
            }

            contentHost.Clear();

            var box = new OsuTextBox
            {
                RelativeSizeAxes = Axes.X,
                PlaceholderText = "输入歌名，回车重新搜索",
                Text = current.Name,
            };

            var hint = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 15))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            hint.AddText($"为《{current.DisplayText}》找歌词：点选同名歌曲即可套用它的歌词、歌名、歌手与封面（不会切换播放）。",
                t => t.Colour = Color4.Gray);

            var resultsHost = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
            };

            contentHost.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 10),
                Children = new Drawable[] { box, hint, resultsHost },
            });

            searchBox = box;

            box.OnCommit += (_, _) =>
            {
                string keyword = box.Text.Trim();

                if (keyword.Length == 0)
                    return;

                AppLog.Ui.Add($"搜索歌词：“{keyword}”", LogLevel.Important);
                loadLyricsResults(keyword, resultsHost);
            };

            // 打开即出结果；也不再抢输入框焦点，避免一进页面就处于「等待回车」的状态。
            loadLyricsResults(current.Name.Trim(), resultsHost);
        }

        /// <summary>本页搜索请求的序号：只渲染最后一次搜索的结果，避免慢请求覆盖新结果。</summary>
        private int lyricsSearchToken;

        private async void loadLyricsResults(string keyword, FillFlowContainer<Drawable> host)
        {
            int token = ++lyricsSearchToken;

            host.Clear();
            host.Add(buildLyricsStatus($"正在搜索“{keyword}”…", Color4.Khaki));

            try
            {
                IReadOnlyList<SongInfo> songs = await player.SearchAsync(keyword);

                // 页面已切走（host 被销毁）或又发起了新搜索：这次结果作废。
                if (token != lyricsSearchToken || host.Parent is null)
                {
                    AppLog.Ui.Add($"歌词候选结果已过期，丢弃 {songs.Count} 行");
                    return;
                }

                AppLog.Ui.Add($"歌词候选渲染：{songs.Count} 行");

                host.Clear();

                if (songs.Count == 0)
                {
                    host.Add(buildLyricsStatus($"没有搜到“{keyword}”相关的歌曲。", Color4.LightGray));
                    return;
                }

                var status = buildLyricsStatus("点选一首歌套用它的歌词、歌名、歌手与封面", Color4.Khaki);
                host.Add(status);

                foreach (SongInfo song in songs)
                {
                    SongInfo captured = song;

                    host.Add(new SongRow(player, captured)
                    {
                        // 与普通列表不同：这里不播放，只借歌词。
                        Action = () => _ = applyLyricsAsync(captured, status),
                    });
                }
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"歌词搜索失败：{e.Message}", LogLevel.Error, e);

                if (token == lyricsSearchToken && host.Parent is not null)
                {
                    host.Clear();
                    host.Add(buildLyricsStatus($"搜索失败：{e.Message}", danger_colour));
                }
            }
        }

        private static SpriteText buildLyricsStatus(string text, Color4 colour) => new()
        {
            Font = OsuFont.GetFont(size: 16),
            Colour = colour,
            Text = text,
        };

        private async Task applyLyricsAsync(SongInfo source, SpriteText status)
        {
            AppLog.Ui.Add($"套用歌词：《{source.Name}》- {source.Artist}", LogLevel.Important);
            status.Text = $"正在获取《{source.Name}》的歌词…";

            string message = await player.ApplyLyricsFromAsync(source);

            Scheduler.Add(() => status.Text = message);
        }

        // -------- Song lists --------

        private async void loadSongList(Func<Task<IReadOnlyList<SongInfo>>> loader)
        {
            int version = contentVersion;
            setPlaceholder("加载中…");

            try
            {
                IReadOnlyList<SongInfo> songs = await loader();

                // 加载期间用户切到了别的页面：结果属于旧页面，直接丢弃，避免覆盖当前页面内容。
                if (version != contentVersion)
                {
                    AppLog.Ui.Add($"列表结果已过期（页面已切换），丢弃 {songs.Count} 行");
                    return;
                }

                AppLog.Ui.Add($"列表渲染：{songs.Count} 行");
                showSongs(songs);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"歌曲列表加载失败：{e.Message}", LogLevel.Error, e);

                if (version == contentVersion)
                    setPlaceholder($"加载失败：{e.Message}");
            }
        }

        private void showSongs(IReadOnlyList<SongInfo> songs, Drawable? header = null, Action<SongRow, SongInfo>? decorateRows = null)
        {
            currentList = songs;
            contentHost.Clear();

            if (songs.Count == 0)
            {
                // 有表头时（例如推荐页的刷新按钮）表头本身带说明，别再压一行「暂无内容」。
                if (header is null)
                {
                    setPlaceholder("暂无内容。");
                    return;
                }

                contentHost.Add(header);
                return;
            }

            var flow = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
            };

            if (header is not null)
                flow.Add(header);

            contentHost.Add(flow);
            addSongRowsBatched(flow, songs, decorateRows);

            // 列表一出现就在后台预解析前几首，用户点下去时多半已命中缓存（首次请求同时预热网关连接）。
            player.PrewarmList(songs);

            int vip = songs.Count(s => s.Fee == SongFee.Vip);
            int paid = songs.Count(s => s.Fee == SongFee.Paid);

            if (vip > 0 || paid > 0)
                AppLog.Ui.Add($"列表付费标识：VIP {vip} 首，付费 {paid} 首（共 {songs.Count} 首）");
        }

        /// <summary>
        /// 一批一帧地往 <paramref name="flow"/> 里加 <see cref="SongRow"/>。
        /// 长列表（几百首）一次性建完会把更新线程卡住一整帧甚至更久（每个 SongRow 都要建封面和多个文本子节点、
        /// 触发封面加载），所以改成逐帧增量添加：列表"长出来"的过程界面全程可用。
        /// </summary>
        private void addSongRowsBatched(FillFlowContainer<Drawable> flow, IReadOnlyList<SongInfo> songs, Action<SongRow, SongInfo>? decorateRows = null)
        {
            const int batch_size = 12;
            int next = 0;

            void addBatch()
            {
                // 面板切走或列表重绘后 flow 已从树上移除（contentHost.Clear() 会把它销毁），必须停手。
                if (flow.Parent is null)
                    return;

                int end = Math.Min(next + batch_size, songs.Count);

                for (; next < end; next++)
                {
                    int index = next;
                    var row = new SongRow(player, songs[index])
                    {
                        Action = () => _ = player.PlayAtAsync(currentList, index),
                    };

                    decorateRows?.Invoke(row, songs[index]);
                    flow.Add(row);
                }

                if (next < songs.Count)
                    Scheduler.AddDelayed(addBatch, 0);
            }

            addBatch();
        }

        // -------- 本地/历史列表管理 --------

        private void buildHistory()
        {
            deleteSelectedButton = null;
            selectAllButton = null;

            showSongs(player.History.ToList(), buildSelectionToolbar(),
                (row, song) => decorateManageableRow(PanelKind.History, row, song));
        }

        /// <summary>“多选 / 取消 / 删除选中(n)”工具栏。</summary>
        private Drawable buildSelectionToolbar()
        {
            var toolbar = new FillFlowContainer
            {
                AutoSizeAxes = Axes.Both,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(14, 0),
            };

            if (!selectionMode)
            {
                toolbar.Add(new UiTextButton("多选", () =>
                {
                    selectionMode = true;
                    selectedKeys.Clear();
                    refreshSelectionPage();
                }, 18));

                return toolbar;
            }

            toolbar.Add(new UiTextButton("取消", () =>
            {
                selectionMode = false;
                selectedKeys.Clear();
                deleteSelectedButton = null;
                selectAllButton = null;
                refreshSelectionPage();
            }, 18));

            // 全选 / 取消全选：只作用于当前显示的列表（本地音乐里被搜索过滤后的结果）。
            selectAllButton = new UiTextButton(selectAllLabel(), toggleSelectAll, 18);
            toolbar.Add(selectAllButton);

            deleteSelectedButton = new UiTextButton(deleteSelectionLabel(), confirmDeleteSelected, 18)
            {
                LabelColour = selectedKeys.Count > 0 ? danger_colour : Color4.Gray,
            };

            toolbar.Add(deleteSelectedButton);
            return toolbar;
        }

        private string deleteSelectionLabel() => $"删除选中 ({selectedKeys.Count})";

        /// <summary>当前显示的列表是否已全部选中（决定「全选」按钮显示成「取消全选」）。</summary>
        private bool allSelected => currentList.Count > 0
                                    && currentList.All(song => selectedKeys.Contains(MusicPlayer.KeyOf(song)));

        private string selectAllLabel() => allSelected ? "取消全选" : "全选";

        /// <summary>全选当前显示的列表；已经全选时再点一次取消全部选中。</summary>
        private void toggleSelectAll()
        {
            if (allSelected)
            {
                selectedKeys.Clear();
            }
            else
            {
                foreach (SongInfo song in currentList)
                    selectedKeys.Add(MusicPlayer.KeyOf(song));
            }

            refreshSelectionPage();
        }

        private void refreshSelectionCount()
        {
            if (deleteSelectedButton is null)
                return;

            deleteSelectedButton.Text = deleteSelectionLabel();
            deleteSelectedButton.LabelColour = selectedKeys.Count > 0 ? danger_colour : Color4.Gray;

            if (selectAllButton is not null)
                selectAllButton.Text = selectAllLabel();
        }

        private void refreshSelectionPage()
        {
            if (currentKind == PanelKind.Local)
                buildLocal();
            else if (currentKind == PanelKind.History)
                buildHistory();
        }

        private void decorateManageableRow(PanelKind kind, SongRow row, SongInfo song)
        {
            row.Selectable = selectionMode;

            if (selectionMode)
            {
                string key = MusicPlayer.KeyOf(song);
                row.SetSelected(selectedKeys.Contains(key));

                row.SelectionToggled = () =>
                {
                    if (row.IsSelected)
                        selectedKeys.Add(key);
                    else
                        selectedKeys.Remove(key);

                    refreshSelectionCount();
                };

                return;
            }

            // 多选时关掉左滑，避免和「点击选中」的手势冲突。
            row.SwipeDeleteRequested = () => confirmDelete(kind, [song]);
        }

        private void confirmDeleteSelected()
        {
            if (selectedKeys.Count == 0)
                return;

            List<SongInfo> songs = currentList.Where(song => selectedKeys.Contains(MusicPlayer.KeyOf(song))).ToList();

            if (songs.Count > 0)
                confirmDelete(currentKind, songs);
        }

        private void confirmDelete(PanelKind kind, IReadOnlyList<SongInfo> songs)
        {
            if (songs.Count == 0)
                return;

            string message = songs.Count == 1
                ? $"确定删除《{songs[0].Name}》吗？此操作不可恢复。"
                : $"确定删除选中的 {songs.Count} 首歌吗？此操作不可恢复。";

            if (kind == PanelKind.Local)
                message += "\n仅从本地库移除，不会删除磁盘上的原始文件。";

            showConfirm("删除确认", message, () =>
            {
                if (kind == PanelKind.Local)
                    player.RemoveLocalTracks(songs);
                else if (kind == PanelKind.History)
                    player.RemoveHistoryTracks(songs);

                selectionMode = false;
                selectedKeys.Clear();
                deleteSelectedButton = null;
                selectAllButton = null;

                if (currentKind == kind)
                    refreshSelectionPage();
            });
        }

        /// <summary>使用 osu! 原生确认框；删除按钮为 danger 类型（按住确认，红底）。</summary>
        private void showConfirm(string title, string message, Action onConfirm)
        {
            dialogOverlay.Push(new ConfirmDialog(message, onConfirm)
            {
                HeaderText = title,
                BodyText = message,
                Icon = FontAwesome.Solid.Trash,
                Buttons = new PopupDialogButton[]
                {
                    new PopupDialogDangerousButton
                    {
                        Text = "删除",
                        Action = onConfirm,
                    },
                    new PopupDialogCancelButton
                    {
                        Text = "取消",
                    },
                },
            });
        }

        // -------- 本地音乐 --------

        /// <summary>本地库的过滤关键词（歌名或歌手任一命中即显示）。</summary>
        private string localFilter = string.Empty;

        /// <summary>本地音乐当前的排序方式（面板内记住，切页不丢）。</summary>
        private LocalSortMode localSort = new(LocalSortField.FileName, false);

        /// <summary>本次重绘读到的文件属性，排序与行尾附加信息共用同一份，避免每首歌读两次磁盘。</summary>
        private readonly Dictionary<string, LocalFileFacts> localFacts = new(StringComparer.OrdinalIgnoreCase);

        private static readonly Color4 sort_active_colour = new(255, 102, 171, 255);
        private static readonly Color4 sort_idle_colour = new(200, 200, 215, 255);
        private static readonly Color4 sort_label_colour = new(150, 150, 168, 255);

        private void buildLocal()
        {
            contentHost.Clear();

            var importButton = new OsuPlayerButton
            {
                Width = 150,
                Height = 38,
                Text = "导入音乐",
                Action = importLocalAsync,
            };

            var hint = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 16))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            hint.AddText("支持 osu! 谱面包（.osz / .olz）、.osu timing 文件与 mp3 / flac / wav / ogg / m4a 等音频，可多选；也可以直接把文件拖进窗口导入", t => t.Colour = Color4.Gray);

            var searchBox = new OsuTextBox
            {
                RelativeSizeAxes = Axes.X,
                PlaceholderText = "搜索本地音乐（歌名或歌手）",
                Text = localFilter,
            };

            var rowsHost = new FillFlowContainer<Drawable>
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
            };

            // 操作行：导入按钮常驻；未进入多选时「多选」跟在它右边。
            var actionRow = new FillFlowContainer
            {
                AutoSizeAxes = Axes.Both,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(18, 0),
                Children = selectionMode
                    ? new Drawable[] { importButton }
                    : new Drawable[] { importButton, buildSelectionToolbar() },
            };

            var headerChildren = new List<Drawable> { actionRow };

            // 多选工具条（取消 / 全选 / 删除选中）另起一行：150px 的导入按钮 + 三个按钮同排会超出面板宽度。
            if (selectionMode)
                headerChildren.Add(buildSelectionToolbar());

            headerChildren.Add(hint);
            headerChildren.Add(searchBox);
            headerChildren.Add(buildLocalSortControls());

            contentHost.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
                Children = new Drawable[]
                {
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 6),
                        Margin = new MarginPadding { Bottom = 8 },
                        Children = headerChildren,
                    },
                    rowsHost,
                },
            });

            searchBox.Current.BindValueChanged(e =>
            {
                localFilter = e.NewValue ?? string.Empty;
                rebuildLocalRows(rowsHost);
            }, true);
        }

        /// <summary>
        /// 本地音乐的排序选择器：第一行选字段，第二行选方向。
        /// 面板只有 400px 宽，14 种「字段 + 方向」组合不塞进一个下拉，而是拆成两排按钮，
        /// 当前生效的字段与方向用粉色标出。
        /// </summary>
        private Drawable buildLocalSortControls()
        {
            // 面板内容区只有约 362px 宽（400 - 左右 padding - 滚动条），而 FillFlowContainer
            // 横向排列时【不会换行】，超出部分直接溢出被面板裁掉。所以这里手动分两排：
            // 短标签一排，四字标签一排，两排都留足余量。
            var fieldRows = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 4),
                Children = new Drawable[]
                {
                    buildSortRow("排序", new[] { LocalSortField.FileName, LocalSortField.Title, LocalSortField.Artist }),
                    buildSortRow(null, new[] { LocalSortField.Modified, LocalSortField.Created, LocalSortField.Size, LocalSortField.Extension }),
                },
            };

            var directionRow = new FillFlowContainer
            {
                AutoSizeAxes = Axes.Both,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(4, 4),
            };

            directionRow.Add(new SpriteText
            {
                Font = OsuFont.GetFont(size: 15),
                Text = "方向",
                Colour = sort_label_colour,
                Margin = new MarginPadding { Right = 2, Top = 6 },
            });

            foreach (bool descending in new[] { false, true })
            {
                bool captured = descending;

                directionRow.Add(new UiTextButton(descending ? "倒序" : "正序",
                    () => setLocalSort(localSort.Field, captured), 15, new MarginPadding { Horizontal = 6, Vertical = 4 })
                {
                    LabelColour = localSort.Descending == descending ? sort_active_colour : sort_idle_colour,
                });
            }

            return new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 4),
                Children = new Drawable[] { fieldRows, directionRow },
            };
        }

        /// <summary>
        /// 一排排序字段按钮。<paramref name="label"/> 为 null 时用等宽占位撑出与首排标题相同的缩进，
        /// 让两排按钮左边缘对齐。
        /// </summary>
        private Drawable buildSortRow(string? label, IReadOnlyList<LocalSortField> fields)
        {
            var row = new FillFlowContainer
            {
                AutoSizeAxes = Axes.Both,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(3, 4),
            };

            if (label is null)
            {
                // 与「排序」二字 + 右侧留白等宽。
                row.Add(new Container { Width = 32 });
            }
            else
            {
                row.Add(new SpriteText
                {
                    Font = OsuFont.GetFont(size: 15),
                    Text = label,
                    Colour = sort_label_colour,
                    // 按钮自带 4px 上下留白，标题下移这么多才能和按钮文字同一条基线。
                    Margin = new MarginPadding { Right = 2, Top = 6 },
                });
            }

            foreach (LocalSortField field in fields)
            {
                LocalSortField captured = field;

                row.Add(new UiTextButton(new LocalSortMode(field, localSort.Descending).FieldLabel,
                    () => setLocalSort(captured, localSort.Descending), 15, new MarginPadding { Horizontal = 6, Vertical = 4 })
                {
                    LabelColour = localSort.Field == field ? sort_active_colour : sort_idle_colour,
                });
            }

            return row;
        }

        /// <summary>切换排序方式并重绘列表；字段与方向都没变时不做任何事。</summary>
        private void setLocalSort(LocalSortField field, bool descending)
        {
            if (localSort.Field == field && localSort.Descending == descending)
                return;

            localSort = new LocalSortMode(field, descending);
            AppLog.Ui.Add($"本地音乐排序：{localSort}", LogLevel.Important);
            buildLocal();
        }

        /// <summary>按当前过滤词与排序方式重建本地列表；行容器整体换掉，旧的逐帧添加到一半也会自动停下。</summary>
        private void rebuildLocalRows(FillFlowContainer<Drawable> host)
        {
            host.Clear();

            string keyword = localFilter.Trim();
            List<SongInfo> all = player.LocalTracks.ToList();

            IReadOnlyList<SongInfo> matches = keyword.Length == 0
                ? all
                : all.Where(song => matchesLocalFilter(song, keyword)).ToList();

            localFacts.Clear();

            foreach (SongInfo song in matches)
                localFacts[factsKey(song)] = LocalFileFacts.Read(song.LocalPath);

            matches = localSort.Apply(matches, factsFor);

            // 点击播放走的是 currentList，列表被过滤后应该只在命中结果里连播。
            currentList = matches;

            if (all.Count == 0)
            {
                var empty = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 20))
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                };
                empty.AddText("本地库为空，点上面的按钮导入。", t => t.Colour = Color4.LightGray);
                host.Add(empty);
                return;
            }

            if (matches.Count == 0)
            {
                var empty = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 20))
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                };
                empty.AddText($"没有找到包含“{keyword}”的歌曲或歌手。", t => t.Colour = Color4.LightGray);
                host.Add(empty);
                return;
            }

            addSongRowsBatched(host, matches, (row, song) =>
            {
                string extra = localSort.ExtraText(song, factsFor(song));

                // 未解析到元数据的本地曲目，歌名本身就是文件名：再在右边重复一遍没有意义。
                row.ExtraInfo = string.Equals(extra, song.Name, StringComparison.OrdinalIgnoreCase) ? null : extra;
                decorateManageableRow(PanelKind.Local, row, song);
            });
        }

        private LocalFileFacts factsFor(SongInfo song)
            => localFacts.TryGetValue(factsKey(song), out LocalFileFacts facts) ? facts : LocalFileFacts.Empty;

        private static string factsKey(SongInfo song) => song.LocalPath ?? song.Hash;

        private static bool matchesLocalFilter(SongInfo song, string keyword)
            => song.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
               || song.Artist.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        private async void importLocalAsync()
        {
            AppLog.Ui.Add("点击导入本地音乐", LogLevel.Important);

            string[] paths;

            try
            {
                // The native dialog blocks until the user is done, so it must not run on the update thread.
                paths = await Task.Run(() => FilePicker.PickMediaFiles());
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"打开文件对话框失败：{e.Message}", LogLevel.Error, e);
                return;
            }

            if (paths.Length == 0)
            {
                AppLog.Ui.Add("导入已取消（未选择文件）");
                return;
            }

            AppLog.Ui.Add($"已选择 {paths.Length} 个文件，开始导入", LogLevel.Important);

            try
            {
                int added = await player.ImportLocalAsync(paths);
                AppLog.Ui.Add($"本地导入结果：新增 {added} 首，本地库共 {player.LocalTracks.Count} 首", LogLevel.Important);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"本地导入失败：{e.Message}", LogLevel.Error, e);
            }
        }

        // -------- Playlists --------

        private async void buildPlaylists()
        {
            int version = contentVersion;
            setPlaceholder("加载中…");

            try
            {
                IReadOnlyList<PlaylistInfo> playlists = await player.GetPlaylistsAsync();

                if (version != contentVersion)
                {
                    AppLog.Ui.Add($"歌单广场结果已过期（页面已切换），丢弃 {playlists.Count} 个歌单");
                    return;
                }

                AppLog.Ui.Add($"歌单广场渲染：{playlists.Count} 个歌单");
                contentHost.Clear();

                var flow = new FillFlowContainer<Drawable>
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 6),
                };

                foreach (PlaylistInfo playlist in playlists)
                {
                    var captured = playlist;
                    flow.Add(new PlaylistRow(player, captured)
                    {
                        Action = () => openPlaylist(captured),
                    });
                }

                contentHost.Add(flow);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"歌单广场加载失败：{e.Message}", LogLevel.Error, e);

                if (version == contentVersion)
                    setPlaceholder($"加载失败：{e.Message}");
            }
        }

        private async void openPlaylist(PlaylistInfo playlist)
        {
            AppLog.Ui.Add($"打开歌单：《{playlist.Name}》（collection {playlist.CollectionId}）", LogLevel.Important);
            pushNavigation(playlist.Name, buildPlaylists);
            int version = contentVersion;
            setPlaceholder("加载中…");

            try
            {
                IReadOnlyList<SongInfo> songs = await player.GetPlaylistTracksAsync(playlist.CollectionId);

                if (version != contentVersion)
                {
                    AppLog.Ui.Add($"歌单歌曲结果已过期（页面已切换），丢弃《{playlist.Name}》的 {songs.Count} 首");
                    return;
                }

                showSongs(songs);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"歌单歌曲加载失败《{playlist.Name}》：{e.Message}", LogLevel.Error, e);

                if (version == contentVersion)
                    setPlaceholder($"加载失败：{e.Message}");
            }
        }

        // -------- Rankings --------

        private async void buildRanking()
        {
            int version = contentVersion;
            setPlaceholder("加载中…");

            try
            {
                IReadOnlyList<RankInfo> ranks = await player.GetRankingsAsync();

                if (version != contentVersion)
                {
                    AppLog.Ui.Add($"排行榜结果已过期（页面已切换），丢弃 {ranks.Count} 个榜单");
                    return;
                }

                AppLog.Ui.Add($"排行榜渲染：{ranks.Count} 个榜单");
                contentHost.Clear();

                var flow = new FillFlowContainer<Drawable>
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 6),
                };

                foreach (RankInfo rank in ranks)
                {
                    var captured = rank;
                    flow.Add(new RankingRow(player, captured)
                    {
                        Action = () => openRanking(captured),
                    });
                }

                contentHost.Add(flow);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"排行榜加载失败：{e.Message}", LogLevel.Error, e);

                if (version == contentVersion)
                    setPlaceholder($"加载失败：{e.Message}");
            }
        }

        private async void openRanking(RankInfo rank)
        {
            AppLog.Ui.Add($"打开排行榜：《{rank.Name}》（rank {rank.Id}）", LogLevel.Important);
            pushNavigation(rank.Name, buildRanking);
            int version = contentVersion;
            setPlaceholder("加载中…");

            try
            {
                IReadOnlyList<SongInfo> songs = await player.GetRankingTracksAsync(rank.Id);

                if (version != contentVersion)
                {
                    AppLog.Ui.Add($"排行榜歌曲结果已过期（页面已切换），丢弃《{rank.Name}》的 {songs.Count} 首");
                    return;
                }

                showSongs(songs);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"排行榜歌曲加载失败《{rank.Name}》：{e.Message}", LogLevel.Error, e);

                if (version == contentVersion)
                    setPlaceholder($"加载失败：{e.Message}");
            }
        }

        // -------- Account / QR login --------

        /// <summary>
        /// 平台选择器。两个平台的账号彼此独立，这里只切换「当前操作的平台」：
        /// 之后搜索、推荐、登录都走所选平台，队列里已有的歌仍按各自平台继续播放。
        /// </summary>
        private void addPlatformSelector(FillFlowContainer host)
        {
            var row = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(8, 0),
            };

            foreach (MusicPlatform platform in new[] { MusicPlatform.KuGou, MusicPlatform.NetEase })
            {
                var button = new OsuPlayerButton
                {
                    Width = 160,
                    Height = 38,
                    Text = platform.DisplayName(),
                };

                button.BackgroundColour = platform == player.ActivePlatform.Value ? tab_active_colour : tab_idle_colour;

                MusicPlatform captured = platform;
                button.Action = () =>
                {
                    if (captured == player.ActivePlatform.Value)
                        return;

                    AppLog.Ui.Add($"切换音乐平台：{captured.DisplayName()}", LogLevel.Important);
                    player.SwitchPlatform(captured);
                    buildAccount();
                };

                row.Add(button);
            }

            host.Add(row);
        }

        /// <summary>网易云账号资料。会员等权益以官方 App 为准，这里只展示身份与退出登录。</summary>
        private void buildNetEaseProfile(FillFlowContainer host)
        {
            var avatar = new OnlineSprite(player.OnlineTextures)
            {
                Width = 96,
                Height = 96,
                Colour = Color4.White,
            };

            var nicknameText = new SpriteText
            {
                Text = "加载中…",
                Font = OsuFont.GetFont(size: 24, weight: FontWeight.Bold),
            };

            var idText = new SpriteText
            {
                Text = $"网易云用户 ID：{player.LoginUserId}",
                Font = OsuFont.GetFont(size: 18),
                Colour = Color4.LightGray,
            };

            // 性别 / 生日 / 乐龄各占一行：头像占掉 96px 之后信息列只剩两百多像素，
            // 挤成一行会被面板右边裁掉（性别是「未知」时更长，末尾的「年」直接看不到）。
            var genderText = new SpriteText
            {
                Text = "性别：查询中…",
                Font = OsuFont.GetFont(size: 18),
                Colour = Color4.LightGray,
            };

            var birthdayText = new SpriteText
            {
                Text = "生日：查询中…",
                Font = OsuFont.GetFont(size: 18),
                Colour = Color4.LightGray,
            };

            var ageText = new SpriteText
            {
                Text = "乐龄：查询中…",
                Font = OsuFont.GetFont(size: 18),
                Colour = Color4.LightGray,
            };

            var logoutButton = new OsuPlayerButton
            {
                Width = 160,
                Height = 38,
                Text = "退出网易云账号",
            };

            host.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 12),
                Children = new Drawable[]
                {
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(16, 0),
                        Children = new Drawable[]
                        {
                            new Container
                            {
                                Width = 96,
                                Height = 96,
                                Child = avatar,
                            },
                            new FillFlowContainer
                            {
                                AutoSizeAxes = Axes.Both,
                                Direction = FillDirection.Vertical,
                                Spacing = new Vector2(0, 6),
                                Children = new Drawable[] { nicknameText, idText, genderText, birthdayText, ageText },
                            },
                        },
                    },
                    loginHint("网易云账号与酷狗账号相互独立；会员曲目需要该账号自身拥有网易云会员权益。"),
                    loginHint("歌单与收藏的账号级管理请在网易云音乐 App 内进行；本应用只做登录与在线播放。"),
                    logoutButton,
                },
            });

            logoutButton.Action = () =>
            {
                AppLog.Ui.Add("退出网易云账号", LogLevel.Important);
                player.Logout();
                buildAccount();
            };

            loadProfile();

            async void loadProfile()
            {
                try
                {
                    MusicPlayer.AccountProfile? profile = await player.GetProfileAsync();

                    Scheduler.Add(() =>
                    {
                        // 面板可能已被切换平台/关闭，回来时先确认还是网易云且仍登录。
                        if (player.ActivePlatform.Value != MusicPlatform.NetEase || !player.LoggedIn.Value)
                            return;

                        if (profile is null)
                        {
                            nicknameText.Text = "网易云用户";
                            return;
                        }

                        nicknameText.Text = profile.Nickname;
                        idText.Text = $"网易云用户 ID：{profile.UserId}";

                        if (!string.IsNullOrEmpty(profile.AvatarUrl))
                            avatar.SetUrl(profile.AvatarUrl);

                        genderText.Text = $"性别：{profile.Gender}";
                        birthdayText.Text = $"生日：{profile.Birthday}";
                        ageText.Text = $"乐龄：{profile.MusicAge}";
                    });
                }
                catch (Exception e)
                {
                    AppLog.Ui.Add($"网易云资料加载失败：{e.Message}", LogLevel.Error, e);

                    Scheduler.Add(() =>
                    {
                        if (player.ActivePlatform.Value == MusicPlatform.NetEase)
                        {
                            genderText.Text = "资料加载失败";
                            birthdayText.Text = string.Empty;
                            ageText.Text = string.Empty;
                        }
                    });
                }
            }
        }

        private void buildAccount()
        {
            // 其它面板都会先清空；这里以前漏了，导致登录成功后账号信息被追加在二维码下面、
            // 二维码一直留在界面上。
            contentHost.Clear();

            // 切换账号/平台时停掉仍在后台跑的二维码轮询，避免用旧 key 继续请求。
            stopQrPolling();
            stopWeChatPolling();

            // 平台选择器 + 登录/资料必须放在同一个纵向流里：contentHost 是普通 Container，
            // 直接加两个子项会重叠。
            var root = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 16),
            };

            contentHost.Add(root);

            addPlatformSelector(root);

            if (!player.LoggedIn.Value)
            {
                buildLoginPanel(root);
                return;
            }

            if (player.ActivePlatform.Value == MusicPlatform.NetEase)
            {
                buildNetEaseProfile(root);
                return;
            }

            buildProfile();

            void buildProfile()
            {
                var avatar = new OnlineSprite(player.OnlineTextures)
                {
                    Width = 96,
                    Height = 96,
                    Colour = Color4.White,
                };

                var nicknameText = new SpriteText
                {
                    Text = "加载中…",
                    Font = OsuFont.GetFont(size: 24, weight: FontWeight.Bold),
                };

                var idText = new SpriteText
                {
                    Text = $"酷狗用户 ID：{player.LoginUserId}",
                    Font = OsuFont.GetFont(size: 18),
                    Colour = Color4.LightGray,
                };

                var ageText = new SpriteText
                {
                    Text = "乐龄：查询中…",
                    Font = OsuFont.GetFont(size: 18),
                    Colour = Color4.LightGray,
                };

                var genderText = new SpriteText
                {
                    Text = "性别：查询中…",
                    Font = OsuFont.GetFont(size: 18),
                    Colour = Color4.LightGray,
                };

                var birthdayText = new SpriteText
                {
                    Text = "生日：查询中…",
                    Font = OsuFont.GetFont(size: 18),
                    Colour = Color4.LightGray,
                };

                // 会员权益行：按接口实际开通的档位动态生成（超级VIP / 豪华VIP / 概念会员 / 畅听会员）。
                var vipFlow = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 6),
                    Children = new Drawable[]
                    {
                        new SpriteText
                        {
                            Text = "会员：查询中…",
                            Font = OsuFont.GetFont(size: 18),
                            Colour = Color4.LightGray,
                        },
                    },
                };

                var messageText = new SpriteText
                {
                    Text = string.Empty,
                    Font = OsuFont.GetFont(size: 16),
                    Colour = Color4.Khaki,
                };

                var claimButton = new OsuPlayerButton
                {
                    Width = 150,
                    Height = 38,
                    Text = "领取畅听会员",
                };

                var upgradeButton = new OsuPlayerButton
                {
                    Width = 150,
                    Height = 38,
                    Text = "升级概念会员",
                };

                var logoutButton = new OsuPlayerButton
                {
                    Width = 150,
                    Height = 38,
                    Text = "退出登录",
                };

                root.Add(new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 14),
                    Children = new Drawable[]
                    {
                        new Container
                        {
                            Width = 96,
                            Height = 96,
                            Child = avatar,
                        },
                        nicknameText,
                        idText,
                        ageText,
                        genderText,
                        birthdayText,
                        vipFlow,
                        new FillFlowContainer
                        {
                            AutoSizeAxes = Axes.Both,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(10, 0),
                            Children = new Drawable[]
                            {
                                claimButton,
                                upgradeButton,
                            },
                        },
                        messageText,
                        logoutButton,
                    },
                });

                logoutButton.Action = () =>
                {
                    AppLog.Ui.Add("点击退出登录", LogLevel.Important);
                    player.Logout();
                    buildAccount();
                };

                bool busy = false;

                async void runVipAction(string label, Func<Task<string>> action)
                {
                    if (busy)
                        return;

                    busy = true;
                    AppLog.Ui.Add($"点击{label}", LogLevel.Important);
                    Scheduler.Add(() => messageText.Text = $"{label}中…");

                    string message = await action();

                    Scheduler.Add(() =>
                    {
                        messageText.Text = message;
                        busy = false;
                    });

                    await refreshVipLines();

                    // 权益可能已经变化，重试当前曲目。
                    Scheduler.Add(player.RetryCurrentTrackAfterVipChange);
                }

                claimButton.Action = () => runVipAction("领取畅听会员", player.ClaimDailyListenVipAsync);
                upgradeButton.Action = () => runVipAction("升级概念会员", player.UpgradeConceptVipAsync);

                async Task refreshVipLines()
                {
                    MusicPlayer.AccountVip vip = await player.GetVipExpiriesAsync();
                    Scheduler.Add(() =>
                    {
                        vipFlow.Clear();

                        foreach (MusicPlayer.VipMembership entry in vip.Memberships)
                        {
                            vipFlow.Add(new SpriteText
                            {
                                Text = $"{entry.Label}：{entry.Expiry}",
                                Font = OsuFont.GetFont(size: 18),
                                Colour = Color4.LightGray,
                            });
                        }
                    });
                }

                async void loadProfile()
                {
                    MusicPlayer.AccountProfile? profile = await player.GetProfileAsync();

                    if (profile is not null)
                    {
                        Scheduler.Add(() =>
                        {
                            nicknameText.Text = profile.Nickname;
                            ageText.Text = $"乐龄：{profile.MusicAge}";
                            genderText.Text = $"性别：{profile.Gender}";
                            birthdayText.Text = $"生日：{profile.Birthday}";

                            if (!string.IsNullOrEmpty(profile.AvatarUrl))
                                avatar.SetUrl(profile.AvatarUrl);
                        });
                    }

                    await refreshVipLines();
                }

                loadProfile();
            }
        }

        /// <summary>
        /// 未登录时的面板：上面一排登录方式，下面按选择切换表单。
        /// 除「酷狗扫码」外的几种都对齐 EchoMusic 的登录模块（验证码 / 账号密码 / 微信 / token 快速登录）。
        /// </summary>
        private void buildLoginPanel(FillFlowContainer host)
        {
            // 网易云目前只提供扫码登录，直接给二维码，不显示酷狗那排登录方式。
            if (player.ActivePlatform.Value == MusicPlatform.NetEase)
            {
                var netEaseHost = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 12),
                };

                host.Add(netEaseHost);
                netEaseHost.Add(loginHint("网易云账号与酷狗账号相互独立；本应用仅支持扫码登录。"));
                buildQrLoginForm(netEaseHost);
                return;
            }

            var methodRow = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(8, 0),
            };

            var formHost = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 12),
            };

            host.Add(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 16),
                Children = new Drawable[] { methodRow, formHost },
            });

            var buttons = new List<(string Kind, OsuPlayerButton Button)>();

            void select(string kind)
            {
                // 切方式时把上一个方式的轮询停掉，否则二维码会继续在后台轮询。
                stopQrPolling();
                stopWeChatPolling();

                foreach ((string k, OsuPlayerButton button) in buttons)
                    button.BackgroundColour = k == kind ? tab_active_colour : tab_idle_colour;

                formHost.Clear();

                switch (kind)
                {
                    case "sms":
                        buildSmsLoginForm(formHost);
                        break;

                    case "password":
                        buildPasswordLoginForm(formHost);
                        break;

                    case "wechat":
                        buildWeChatLoginForm(formHost);
                        break;

                    case "token":
                        buildTokenLoginForm(formHost);
                        break;

                    default:
                        buildQrLoginForm(formHost);
                        break;
                }
            }

            foreach ((string kind, string label) in new[]
                     {
                         ("qrcode", "酷狗扫码"), ("sms", "验证码"), ("password", "账号密码"),
                         ("wechat", "微信"), ("token", "快速登录"),
                     })
            {
                var button = new OsuPlayerButton
                {
                    Width = 96,
                    Height = 34,
                    Text = label,
                };

                string captured = kind;
                button.Action = () => select(captured);

                buttons.Add((kind, button));
                methodRow.Add(button);
            }

            select("qrcode");
        }

        /// <summary>扫码登录（当前平台由账号面板顶部的平台选择器决定）。</summary>
        private void buildQrLoginForm(FillFlowContainer host)
        {
            var statusText = new SpriteText
            {
                Text = $"请使用{player.ActivePlatform.Value.DisplayName()} App 扫码登录",
                Font = OsuFont.GetFont(size: 20),
                Colour = Color4.LightGray,
            };

            var qrSprite = new OnlineSprite(player.OnlineTextures)
            {
                Width = 220,
                Height = 220,
                Colour = Color4.White,
            };

            var refreshButton = new OsuPlayerButton
            {
                Width = 160,
                Height = 38,
                Text = "刷新二维码",
                Alpha = 0,
            };

            host.Add(new Container
            {
                Width = 220,
                Height = 220,
                Anchor = Anchor.TopLeft,
                Origin = Anchor.TopLeft,
                Child = qrSprite,
            });

            host.Add(statusText);
            host.Add(refreshButton);

            refreshButton.Action = () =>
            {
                AppLog.Ui.Add("刷新登录二维码");
                refreshButton.Alpha = 0;
                beginQr(qrSprite, statusText, refreshButton);
            };

            beginQr(qrSprite, statusText, refreshButton);
        }

        /// <summary>手机号 + 验证码登录。</summary>
        private void buildSmsLoginForm(FillFlowContainer host)
        {
            OsuTextBox mobile = loginField("手机号");
            OsuTextBox code = loginField("短信验证码");
            OsuPlayerButton send = loginAction("发送验证码");
            OsuPlayerButton login = loginAction("登录");
            SpriteText status = loginHint("未注册的手机号将自动注册");

            send.Action = async () =>
            {
                string number = mobile.Text.Trim();

                if (number.Length == 0)
                {
                    status.Text = "请先填写手机号";
                    return;
                }

                send.Enabled.Value = false;
                status.Text = "正在发送验证码…";

                string? error = await player.SendSmsCodeAsync(number);

                send.Enabled.Value = true;
                status.Text = error ?? "验证码已发送，请查收短信";
            };

            login.Action = async () =>
            {
                string number = mobile.Text.Trim();
                string smsCode = code.Text.Trim();

                if (number.Length == 0 || smsCode.Length == 0)
                {
                    status.Text = "请填写手机号和验证码";
                    return;
                }

                login.Enabled.Value = false;
                status.Text = "正在登录…";

                string? error = await player.LoginBySmsAsync(number, smsCode);

                login.Enabled.Value = true;

                if (error is null)
                {
                    buildAccount();
                    return;
                }

                status.Text = error;
            };

            host.Add(mobile);
            host.Add(code);
            host.Add(actionRow(send, login));
            host.Add(status);
        }

        /// <summary>酷狗账号 + 密码登录。</summary>
        private void buildPasswordLoginForm(FillFlowContainer host)
        {
            OsuTextBox username = loginField("酷狗账号（手机号 / 邮箱 / 用户名）");
            OsuTextBox password = loginField("密码", password: true);
            OsuPlayerButton login = loginAction("登录");
            SpriteText status = loginHint("密码登录由酷狗账号服务校验，不走网页授权");

            login.Action = async () =>
            {
                string account = username.Text.Trim();
                string secret = password.Text;

                if (account.Length == 0 || secret.Length == 0)
                {
                    status.Text = "请填写账号和密码";
                    return;
                }

                login.Enabled.Value = false;
                status.Text = "正在登录…";

                string? error = await player.LoginByPasswordAsync(account, secret);

                login.Enabled.Value = true;

                if (error is null)
                {
                    buildAccount();
                    return;
                }

                status.Text = error;
            };

            host.Add(username);
            host.Add(password);
            host.Add(actionRow(login));
            host.Add(status);
        }

        /// <summary>微信扫码登录（走微信开放平台，再用 openid 换酷狗登录态）。</summary>
        private void buildWeChatLoginForm(FillFlowContainer host)
        {
            var statusText = loginHint("正在获取微信二维码…");

            var qrSprite = new OnlineSprite(player.OnlineTextures)
            {
                Width = 220,
                Height = 220,
                Colour = Color4.White,
            };

            var refreshButton = loginAction("刷新二维码", 160);

            host.Add(new Container
            {
                Width = 220,
                Height = 220,
                Anchor = Anchor.TopLeft,
                Origin = Anchor.TopLeft,
                Child = qrSprite,
            });

            host.Add(statusText);
            host.Add(refreshButton);

            refreshButton.Action = () => beginWeChatQr(qrSprite, statusText, refreshButton);
            beginWeChatQr(qrSprite, statusText, refreshButton);
        }

        /// <summary>
        /// token 快速登录：用手里的登录凭证换一份新登录态。
        /// 必须是「本机还有凭证」才有意义（凭证已被清掉时只能走上面几种）。
        /// </summary>
        private void buildTokenLoginForm(FillFlowContainer host)
        {
            bool hasCredential = player.HasStoredCredential;

            SpriteText status = loginHint(hasCredential
                ? "本机仍有登录凭证，可以直接换一份新的登录态，无需扫码或密码"
                : "本机没有可复用的登录凭证（凭证已被清掉或换了客户端身份），请改用上面几种方式登录");

            var login = loginAction("快速登录");
            login.Enabled.Value = hasCredential;

            login.Action = async () =>
            {
                login.Enabled.Value = false;
                status.Text = "正在快速登录…";

                string? error = await player.LoginByTokenAsync();

                login.Enabled.Value = true;

                if (error is null)
                {
                    buildAccount();
                    return;
                }

                status.Text = error;
            };

            host.Add(login);
            host.Add(status);
        }

        /// <summary>登录表单的输入框（密码框用 osu! 自带的遮字版本）。</summary>
        private static OsuTextBox loginField(string placeholder, bool password = false)
        {
            OsuTextBox box = password ? new OsuPasswordTextBox() : new OsuTextBox();

            box.RelativeSizeAxes = Axes.X;
            box.PlaceholderText = placeholder;
            return box;
        }

        private static SpriteText loginHint(string text) => new SpriteText
        {
            Text = text,
            Font = OsuFont.GetFont(size: 16),
            Colour = Color4.LightGray,
            // 宽度跟随面板（高度由 SpriteText 按文本自动撑开）：长提示才会在面板内换行，而不是溢出到面板外。
            RelativeSizeAxes = Axes.X,
        };

        private static OsuPlayerButton loginAction(string text, float width = 130) => new OsuPlayerButton
        {
            Width = width,
            Height = 36,
            Text = text,
        };

        private static FillFlowContainer actionRow(params Drawable[] children)
        {
            var row = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(8, 0),
            };

            row.AddRange(children);
            return row;
        }

        private async void beginQr(OnlineSprite qrSprite, SpriteText statusText, OsuPlayerButton refreshButton)
        {
            stopQrPolling();

            try
            {
                (string key, string qrImage) = await player.CreateQrAsync();
                qrKey = key;
                qrSprite.SetUrl(qrImage);
                statusText.Text = $"请使用{player.ActivePlatform.Value.DisplayName()} App 扫码登录";
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"二维码获取失败：{e.Message}", LogLevel.Error, e);
                statusText.Text = "二维码获取失败，请刷新";
                refreshButton.Alpha = 1;
                return;
            }

            async void pollOnce()
            {
                if (string.IsNullOrEmpty(qrKey))
                    return;

                int status;
                try
                {
                    status = await player.PollQrAsync(qrKey);
                }
                catch (Exception e)
                {
                    AppLog.Ui.Add($"二维码轮询网络异常：{e.Message}", LogLevel.Error, e);
                    statusText.Text = "网络异常，请刷新二维码";
                    refreshButton.Alpha = 1;
                    stopQrPolling();
                    return;
                }

                switch (status)
                {
                    case 0:
                        AppLog.Ui.Add("登录二维码已过期");
                        statusText.Text = "二维码已过期，请刷新";
                        refreshButton.Alpha = 1;
                        stopQrPolling();
                        break;

                    case 2:
                        AppLog.Ui.Add("二维码已扫码，等待手机确认");
                        statusText.Text = "已扫码，请在手机上确认";
                        break;

                    case 4:
                        statusText.Text = "登录成功";
                        stopQrPolling();
                        // 立刻切成账号面板：二维码与「请扫码」提示要马上消失。
                        buildAccount();
                        break;
                }
            }

            qrPollDelegate = Scheduler.AddDelayed(pollOnce, 2000, true);
            Scheduler.Add(pollOnce);
        }

        private void stopQrPolling()
        {
            qrPollDelegate?.Cancel();
            qrPollDelegate = null;
            qrKey = null;
        }

        // -------- 微信扫码登录 --------

        private ScheduledDelegate? weChatPollDelegate;
        private string? weChatUuid;

        private async void beginWeChatQr(OnlineSprite qrSprite, SpriteText statusText, OsuPlayerButton refreshButton)
        {
            stopWeChatPolling();
            statusText.Text = "正在获取微信二维码…";
            refreshButton.Alpha = 0;

            try
            {
                (string uuid, string image) = await player.CreateWeChatQrAsync();

                if (string.IsNullOrEmpty(image))
                {
                    statusText.Text = "微信二维码获取失败，请刷新";
                    refreshButton.Alpha = 1;
                    return;
                }

                weChatUuid = uuid;
                qrSprite.SetUrl(image);
                statusText.Text = "请使用微信扫码，并在手机上确认";
                AppLog.Ui.Add("已获取微信登录二维码");
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"微信二维码获取失败：{e.Message}", LogLevel.Error, e);
                statusText.Text = $"微信二维码获取失败：{e.Message}";
                refreshButton.Alpha = 1;
                return;
            }

            void pollOnce() => _ = pollWeChatOnce(statusText, refreshButton);

            weChatPollDelegate = Scheduler.AddDelayed(pollOnce, 3000, true);
            Scheduler.Add(pollOnce);
        }

        private async Task pollWeChatOnce(SpriteText statusText, OsuPlayerButton refreshButton)
        {
            if (weChatUuid is not { Length: > 0 } uuid)
                return;

            JObject response;

            try
            {
                response = await player.CheckWeChatQrAsync(uuid);
            }
            catch (Exception e)
            {
                AppLog.Ui.Add($"微信扫码轮询异常：{e.Message}", LogLevel.Error, e);
                statusText.Text = "网络异常，请刷新二维码";
                refreshButton.Alpha = 1;
                stopWeChatPolling();
                return;
            }

            int wxCode = response["wx_errcode"]?.Value<int>() ?? 0;

            switch (wxCode)
            {
                case 404:
                    statusText.Text = "已扫码，请在微信里确认";
                    break;

                case 405:
                    stopWeChatPolling();
                    string? error = await loginWithWeChat(response["wx_code"]?.ToString() ?? string.Empty, statusText);

                    if (error is not null)
                    {
                        statusText.Text = error;
                        refreshButton.Alpha = 1;
                    }

                    break;

                case 403:
                    statusText.Text = "二维码已取消或过期，请刷新";
                    refreshButton.Alpha = 1;
                    stopWeChatPolling();
                    break;
            }
        }

        private async Task<string?> loginWithWeChat(string wxCode, SpriteText statusText)
        {
            if (wxCode.Length == 0)
                return "微信未返回授权码，请刷新二维码重试";

            statusText.Text = "正在完成微信登录…";

            string? error = await player.LoginByWeChatAsync(wxCode);

            if (error is null)
            {
                buildAccount();
                return null;
            }

            return error;
        }

        private void stopWeChatPolling()
        {
            weChatPollDelegate?.Cancel();
            weChatPollDelegate = null;
            weChatUuid = null;
        }

        // -------- Misc --------

        private Action? notificationRefresh;

        private void attachNotificationRefresh()
        {
            detachNotificationRefresh();

            notificationRefresh = () => Schedule(() =>
            {
                // 面板开着时收到新通知就即时刷新（Changed 可能来自任意线程）。
                if (currentKind == PanelKind.Notifications)
                    renderNotifications();
            });

            NotificationCenter.Changed += notificationRefresh;
        }

        private void detachNotificationRefresh()
        {
            if (notificationRefresh is null)
                return;

            NotificationCenter.Changed -= notificationRefresh;
            notificationRefresh = null;
        }

        /// <summary>通知列表：最新的排最前，含时间与来源，长文本自动换行。</summary>
        private void renderNotifications()
        {
            contentHost.Clear();

            IReadOnlyList<NotificationCenter.Entry> all = NotificationCenter.Snapshot();

            if (all.Count == 0)
            {
                setPlaceholder("暂无通知。");
                return;
            }

            var flow = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
            };

            for (int i = all.Count - 1; i >= 0; i--)
                flow.Add(buildNotificationRow(all[i]));

            contentHost.Add(flow);
        }

        private static Drawable buildNotificationRow(NotificationCenter.Entry entry)
        {
            var message = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 16))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            message.AddText(entry.Message, t => t.Colour = Color4.White);

            return new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Children = new Drawable[]
                {
                    new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = new Color4(255, 255, 255, 0.04f),
                    },
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Padding = new MarginPadding(8),
                        Spacing = new Vector2(0, 2),
                        Children = new Drawable[]
                        {
                            new SpriteText
                            {
                                Text = $"{entry.Time:HH:mm:ss}   [{entry.Source}]",
                                Font = OsuFont.GetFont(size: 13),
                                Colour = Color4.Gray,
                            },
                            message,
                        },
                    },
                },
            };
        }

        // -------- 评论（只读） --------

        private Action<ValueChangedEvent<SongInfo?>>? commentsSongChanged;

        private void buildComments()
        {
            detachCommentsRefresh();

            // 面板开着切歌必须立刻重绘：MusicPlayer 切歌时清空了 Comments，但已生成的条目还在画面上。
            commentsSongChanged = _ =>
            {
                if (currentKind == PanelKind.Comments)
                    Schedule(renderComments);
            };

            player.CurrentSong.ValueChanged += commentsSongChanged;
            renderComments();
        }

        private void detachCommentsRefresh()
        {
            if (commentsSongChanged is null)
                return;

            player.CurrentSong.ValueChanged -= commentsSongChanged;
            commentsSongChanged = null;
        }

        private void renderComments()
        {
            contentHost.Clear();

            if (player.CurrentSong.Value is not { } song)
            {
                setPlaceholder("当前没有正在播放的曲目。");
                return;
            }

            // 本地曲目没有 hash / mixsongid，评论池无从定位。
            if (song.IsLocal || song.AlbumAudioId == 0)
            {
                setPlaceholder(song.IsLocal
                    ? "本地导入的曲目没有在线评论。"
                    : "这首歌缺少评论标识（mixsongid），无法读取评论。");
                return;
            }

            var flow = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 12),
            };

            flow.Add(new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 14))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            }.With(t => t.AddText(
                player.CommentTotal.Value > 0 ? $"共 {player.CommentTotal.Value} 条评论（只读）" : "歌曲评论（只读）",
                c => c.Colour = Color4.Gray)));

            foreach (SongComment comment in player.Comments)
                flow.Add(buildCommentRow(comment));

            string status = player.CommentStatus.Value;

            if (!string.IsNullOrEmpty(status))
            {
                var text = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 16))
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                };
                text.AddText(status, t => t.Colour = Color4.LightGray);
                flow.Add(text);
            }

            if (player.Comments.Count > 0 && player.Comments.Count < player.CommentTotal.Value)
                flow.Add(new UiTextButton("加载更多", () => loadComments(song, true), 20));

            contentHost.Add(flow);

            // 首次进入且既没有内容也没有状态：自动拉第一页。
            if (player.Comments.Count == 0 && string.IsNullOrEmpty(status))
                loadComments(song, false);
        }

        /// <summary>
        /// 拉评论并在完成后重绘。MusicPlayer 负责状态与 hash 守卫；这里只管面板重绘。
        /// </summary>
        private void loadComments(SongInfo song, bool append)
        {
            _ = loadCommentsAsync(song, append);

            async Task loadCommentsAsync(SongInfo target, bool appendPage)
            {
                await player.LoadCommentsAsync(target, appendPage).ConfigureAwait(false);

                Schedule(() =>
                {
                    if (currentKind == PanelKind.Comments)
                        renderComments();
                });
            }
        }

        private Drawable buildCommentRow(SongComment comment)
        {
            var message = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 17))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };
            message.AddText(comment.Content, t => t.Colour = Color4.White);

            var column = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 3),
                Children = new Drawable[]
                {
                    new FillFlowContainer
                    {
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(8, 0),
                        Children = new Drawable[]
                        {
                            new SpriteText
                            {
                                Text = comment.UserName,
                                Font = OsuFont.GetFont(size: 15, weight: FontWeight.SemiBold),
                                Colour = Color4.White,
                            },
                            new SpriteText
                            {
                                Text = comment.MetaText,
                                Font = OsuFont.GetFont(size: 13),
                                Colour = Color4.Gray,
                            },
                            new SpriteText
                            {
                                Text = comment.LikeCount > 0 ? $"♥ {comment.LikeCount}" : string.Empty,
                                Font = OsuFont.GetFont(size: 13),
                                Colour = Color4.Gray,
                            },
                        },
                    },
                    message,
                },
            };

            // 子楼：把被回复者与原文压成一行引用，免得看不懂在回谁。
            if (comment.IsReply)
            {
                var quote = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 14))
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                };
                quote.AddText($"回复 @{comment.ReplyToUser}：{comment.ReplyToContent}", t => t.Colour = Color4.Gray);
                column.Add(quote);
            }

            return new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Children = new Drawable[]
                {
                    new OnlineSprite(player.OnlineTextures)
                    {
                        Position = new Vector2(4, 2),
                        Size = new Vector2(32),
                        FillMode = FillMode.Fill,
                    }.With(s => s.SetUrl(comment.AvatarUrl)),
                    new Container
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Padding = new MarginPadding { Left = 46, Right = 4 },
                        Child = column,
                    },
                },
            };
        }

        private void setPlaceholder(string message)
        {
            contentHost.Clear();

            // Errors in particular can be a whole sentence; wrap them inside the panel
            // instead of letting them run past its right edge.
            var text = new TextFlowContainer(t => t.Font = OsuFont.GetFont(size: 20))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            };

            text.AddText(message, t => t.Colour = Color4.LightGray);

            contentHost.Add(text);
        }

        protected override void Dispose(bool isDisposing)
        {
            stopQrPolling();
            detachNotificationRefresh();
            detachCommentsRefresh();
            base.Dispose(isDisposing);
        }

        /// <summary>A header title that reveals its full text on hover when it had to be truncated.</summary>
        private partial class TruncatingTitle : SpriteText, IHasTooltip
        {
            public LocalisableString TooltipText => IsTruncated ? Text : string.Empty;
        }

        /// <summary>
        /// BPM 检测模式下拉框（与「图形」分区同一套 osu! 原生控件），选项文字用中文。
        /// </summary>
        private partial class BpmModeDropdown : FormEnumDropdown<BpmDetectionMode>
        {
            protected override LocalisableString GenerateItemText(BpmDetectionMode item) => item switch
            {
                BpmDetectionMode.Native => "原生（纯 C# 频谱分析）",
                BpmDetectionMode.Onnx => "ONNX（Beat This! 节拍模型）",
                _ => base.GenerateItemText(item),
            };
        }

        /// <summary>
        /// 随机播放挡位下拉框：不重复 / 真随机 / 公平·随机优先 / 公平·均匀优先。
        /// </summary>
        private partial class ShuffleModeDropdown : FormEnumDropdown<ShuffleMode>
        {
            protected override LocalisableString GenerateItemText(ShuffleMode item) => item switch
            {
                ShuffleMode.NoRepeat => "不重复（一轮内每首一次）",
                ShuffleMode.TrueRandom => "真随机（每次独立抽取）",
                ShuffleMode.FairRandomFirst => "公平 · 随机优先",
                ShuffleMode.FairUniformFirst => "公平 · 均匀优先",
                _ => base.GenerateItemText(item),
            };
        }

        /// <summary>
        /// 封面旋转方式下拉框：跟随歌词 / 匀速。
        /// </summary>
        private partial class CoverRotationDropdown : FormEnumDropdown<CoverRotationMode>
        {
            protected override LocalisableString GenerateItemText(CoverRotationMode item) => item switch
            {
                CoverRotationMode.FollowLyrics => "跟随歌词",
                CoverRotationMode.Constant => "匀速",
                _ => base.GenerateItemText(item),
            };
        }

        /// <summary>
        /// 帧率上限下拉框（搬自 FemboyTest）：osu! 用 <see cref="FormEnumDropdown{T}"/>，
        /// 这里只把选项文字换成中文（按枚举名匹配，未知取值回落到 osu! 自己的文案）。
        /// </summary>
        private partial class FrameLimiterDropdown : FormEnumDropdown<FrameSync>
        {
            protected override LocalisableString GenerateItemText(FrameSync item) => item.ToString() switch
            {
                "VSync" => "垂直同步（跟随显示器刷新率）",
                "Limit2x" => "刷新率 ×2",
                "Limit4x" => "刷新率 ×4",
                "Limit8x" => "刷新率 ×8",
                "Unlimited" => "不限制",
                _ => base.GenerateItemText(item),
            };
        }

        /// <summary>窗口模式下拉框，对应框架的 <see cref="FrameworkSetting.WindowMode"/>。</summary>
        private partial class WindowModeDropdown : FormEnumDropdown<WindowMode>
        {
            protected override LocalisableString GenerateItemText(WindowMode item) => item switch
            {
                WindowMode.Windowed => "窗口化",
                WindowMode.Borderless => "无边框全屏",
                WindowMode.Fullscreen => "独占全屏",
                _ => base.GenerateItemText(item),
            };
        }

        /// <summary>线程模式下拉框，对应框架的 <see cref="FrameworkSetting.ExecutionMode"/>。</summary>
        private partial class ThreadingModeDropdown : FormEnumDropdown<ExecutionMode>
        {
            protected override LocalisableString GenerateItemText(ExecutionMode item) => item switch
            {
                ExecutionMode.SingleThread => "单线程",
                ExecutionMode.MultiThreaded => "多线程",
                _ => base.GenerateItemText(item),
            };
        }

        /// <summary>输出设备下拉框：空字符串代表系统默认设备（与 osu! 的音频设备设置一致）。</summary>
        private partial class AudioDeviceDropdown : FormDropdown<string>
        {
            protected override LocalisableString GenerateItemText(string item)
                => string.IsNullOrEmpty(item) ? "默认设备" : base.GenerateItemText(item);
        }
    }
}
