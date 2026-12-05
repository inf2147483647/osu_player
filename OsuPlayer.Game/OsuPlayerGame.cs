using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Performance;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Screens;
using osu.Framework.Statistics;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Graphics.UserInterface;
using osu.Game.Overlays;
using osu.Game.Overlays.Notifications;
using osu.Game.Screens.Edit;
using OsuPlayer.Game.Logging;
using OsuPlayer.Game.Music;
using OsuPlayer.Game.Music.BeatSync;
using OsuPlayer.Game.Screens;

namespace OsuPlayer.Game
{
    public partial class OsuPlayerGame : OsuPlayerGameBase
    {
        [Cached]
        private readonly MusicPlayer musicPlayer = new MusicPlayer();

        /// <summary>
        /// osu!'s notification system, transplanted wholesale: the temporary toast tray and the
        /// permanent history overlay are the same component. Anywhere in the tree can resolve
        /// <see cref="INotificationOverlay"/> and post a <see cref="osu.Game.Overlays.Notifications.Notification"/>.
        /// Toggled with osu!'s standard <c>GlobalAction.ToggleNotifications</c> binding (Ctrl+N).
        /// </summary>
        [Cached(typeof(INotificationOverlay))]
        private readonly NotificationOverlay notifications = new NotificationOverlay
        {
            Anchor = Anchor.TopRight,
            Origin = Anchor.TopRight,
        };

        /// <summary>
        /// osu! 原生弹窗层：删除确认等使用 osu! 的 <see cref="DialogOverlay"/>，
        /// 外观、音效、键盘/手柄操作与 osu! 本体一致。
        /// </summary>
        [Cached(typeof(IDialogOverlay))]
        private readonly DialogOverlay dialogs = new DialogOverlay();

        /// <summary>
        /// osu!'s overlay theme colours. Several osu! controls (SwitchButton, DialogButton, …) resolve
        /// this from their parent tree; osu! ships it per-screen, so the game caches one for every
        /// overlay we host. Pink matches the design draft.
        /// </summary>
        [Cached]
        private readonly OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Pink);

        /// <summary>
        /// Beat divisor used by osu!'s timing controls. In osu! the editor caches this; our timing
        /// split pane hosts <see cref="osu.Game.Screens.Edit.Timing.MetronomeDisplay"/> directly, so we
        /// provide the same dependency here (Ctrl-held subdivision of the metronome).
        /// </summary>
        [Cached]
        private readonly BindableBeatDivisor beatDivisor = new BindableBeatDivisor(4);

        private readonly MusicBeatSyncProvider beatSyncProvider = new MusicBeatSyncProvider();

        /// <summary>
        /// 命令行训练/特征导出时推给 <see cref="TrainingStatusScreen"/> 的进度对象：后台任务写，
        /// 界面每 250ms 读一次。放在这里而不是 Screen 里，是因为任务在屏幕加载完成前就已启动。
        /// </summary>
        private readonly TrainingProgress trainingProgress = new();

        private ScreenStack screenStack = null!;

        /// <summary>
        /// 训练模式目录（命令行 <c>--train-beatmaps &lt;目录&gt;</c>）：启动后用该目录下的真实谱面
        /// 评估自动 BPM / kiai 检测，报告写完就退出，不进主界面。见 <see cref="OsuPlayer.Game.Music.BeatSync.BeatmapTraining"/>。
        /// 追加 <c>--train-onnx</c> 则改用 Beat This! 的 ONNX 结果测速，用来对比两种检测模式。
        /// 追加 <c>--export-kiai-data &lt;目录&gt;</c> 则只导出 kiai ML 训练特征 CSV（每首一个文件），
        /// 供 tools/kiai/train_kiai.py 训练帧分类器。
        /// </summary>
        private readonly string? trainingDirectory;

        private readonly string? trainingReportPath;

        private readonly bool trainingOnnx;

        /// <summary>
        /// 训练并发线程数（<c>--train-threads &lt;n&gt;</c>）。默认串行：BASS 解码流是全局资源，
        /// 并发过高会在部分机器上撞到解码失败；核数足够时可显式调高。报告会记录实际线程数与耗时。
        /// </summary>
        private readonly int trainingThreads = 1;

        /// <summary>
        /// 评测并发线程数（<c>--eval-threads &lt;n&gt;</c>）。默认按核数自动取 核数-4（20 核 → 16），
        /// 与训练一样并行解码多首歌曲；可用参数显式覆盖。
        /// </summary>
        private readonly int evalThreads = Math.Max(1, Environment.ProcessorCount - 4);

        /// <summary>
        /// 特征导出并发线程数（<c>--export-threads &lt;n&gt;</c>）。默认 核数-4；
        /// 导出手动 timing 训练集时由 <c>training/sync_user.py</c> 传入。
        /// </summary>
        private readonly int exportThreads = Math.Max(1, Environment.ProcessorCount - 4);

        private readonly string? kiaiExportDirectory;

        /// <summary>
        /// 下拍模型特征导出（<c>--dump-beat-train=&lt;目录&gt;</c> / <c>--dump-beat-eval=&lt;目录&gt;</c>）：
        /// 用 <c>--train-beatmaps</c> 指定的谱面导出逐拍特征 CSV（训练 = 真值网格 + 半拍负样本；
        /// 评测 = 原生检测网格），可选 <c>--names-filter=&lt;文件&gt;</c> 只导名单内的谱面。写完退出。
        /// </summary>
        private readonly string? dumpBeatTrainDirectory;

        private readonly string? dumpBeatEvalDirectory;

        private readonly string? beatNamesFilterPath;

        /// <summary>BPM 评测模式（<c>--eval-bpm &lt;目录&gt;</c>）：递归评测该目录下的 *.wav，
        /// 真值取同名 .bpm，或用 <c>--bpm-labels &lt;目录&gt;</c> 指定。见 <see cref="BeatmapTraining.EvaluateBpmAsync"/>。</summary>
        private readonly string? bpmEvalDirectory;

        private readonly string? bpmLabelDirectory;

        /// <summary>单曲 BPM 推理（<c>--detect-bpm &lt;音频文件&gt;</c>）：打印 BPM 与分阶段耗时。</summary>
        private readonly string? bpmDetectFile;

        /// <summary>
        /// C# 原生 BPM 特征导出（<c>--export-bpm-features &lt;manifest.json&gt; &lt;features.csv&gt;</c>）：
        /// 对 training 清单里的已下载音频跑 <see cref="BpmFeatureBuilder"/>，输出与 C# 推理逐位同源的
        /// 候选特征与标签，供 Python 训练后回灌 ONNX。写完退出。
        /// </summary>
        private readonly string? bpmFeatureManifestPath;

        private readonly string? bpmFeatureOutputPath;

        /// <summary>
        /// 谱面 BPM 特征导出（<c>--export-beatmap-bpm-features &lt;目录&gt; &lt;csv&gt;</c>）：
        /// 用目录下 .osz 的 [TimingPoints] 作真值，导出与 <c>--export-bpm-features</c>
        /// 同格式的候选特征，配合 <c>--train-threads</c> 并行。用于把真实谱面补进用户样本训练。
        /// </summary>
        private readonly string? beatmapFeatureDirectory;
        private readonly string? beatmapFeatureOutputPath;

        /// <summary>
        /// C# 原生 BPM 端到端评测（<c>--eval-user-bpm &lt;manifest.json&gt; &lt;report.txt&gt;</c>）：
        /// 用完整原生分析管线（含 BpmMl）逐首跑用户手改 timing 的音频，报告原生/模型/真值。
        /// </summary>
        private readonly string? bpmUserEvalManifestPath;

        private readonly string? bpmUserEvalReportPath;

        /// <summary>
        /// 首拍相位诊断（<c>--scan-user-phase &lt;manifest.json&gt; &lt;out.csv&gt;</c>）：比较真值相位、
        /// 全局最优相位与真值邻域最优相位在起音网格上的解释力，判断「首拍对不上」是估计器
        /// 选错峰还是 timing 与音频不在同一时间轴。
        /// </summary>
        private readonly string? phaseScanManifestPath;

        private readonly string? phaseScanOutputPath;

        /// <summary>
        /// 在 C# 导出的特征 CSV 上直接评测 BpmMl（<c>--eval-bpm-features &lt;features.csv&gt; &lt;report.txt&gt;</c>）：
        /// 不解码音频、不重算特征，秒级完成，专门验收「C# 特征 → C# 模型」链路。
        /// </summary>
        private readonly string? bpmFeatureEvalPath;

        private readonly string? bpmFeatureEvalReportPath;

        /// <summary>评论诊断（<c>--comments &lt;hash&gt; &lt;mixsongid&gt; [歌名]</c>）：抓一页评论打印出来。
        /// 评论是纯网络接口、不便单测，用它验证真实的请求签名与解析路径。</summary>
        private readonly string[]? commentProbe;

        /// <summary>
        /// 超级诊断模式（设置页「调试模式」开关，或启动参数 <c>--diagnostics</c>）：
        /// 全量日志 + osu! 原生性能分析 + 性能叠加层 + 周期性线程/GC 快照。
        /// 见 <see cref="applyDiagnostics"/>。
        /// </summary>

        public OsuPlayerGame(string[]? args = null)
        {
            if (args is null)
                return;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--train-beatmaps" && i + 1 < args.Length)
                    trainingDirectory = args[i + 1];
                else if (args[i].StartsWith("--train-beatmaps=", StringComparison.Ordinal))
                    trainingDirectory = args[i]["--train-beatmaps=".Length..];
                else if (args[i] == "--train-onnx")
                    trainingOnnx = true;
                else if (args[i] == "--train-threads" && i + 1 < args.Length
                         && int.TryParse(args[i + 1], out int threads))
                    trainingThreads = Math.Max(1, threads);
                else if (args[i].StartsWith("--train-threads=", StringComparison.Ordinal)
                         && int.TryParse(args[i]["--train-threads=".Length..], out int inlineThreads))
                    trainingThreads = Math.Max(1, inlineThreads);
                else if (args[i] == "--eval-threads" && i + 1 < args.Length
                         && int.TryParse(args[i + 1], out int evalCount))
                    evalThreads = Math.Max(1, evalCount);
                else if (args[i].StartsWith("--eval-threads=", StringComparison.Ordinal)
                         && int.TryParse(args[i]["--eval-threads=".Length..], out int inlineEvalThreads))
                    evalThreads = Math.Max(1, inlineEvalThreads);
                else if (args[i] == "--export-threads" && i + 1 < args.Length
                         && int.TryParse(args[i + 1], out int exportCount))
                    exportThreads = Math.Max(1, exportCount);
                else if (args[i].StartsWith("--export-threads=", StringComparison.Ordinal)
                         && int.TryParse(args[i]["--export-threads=".Length..], out int inlineExportThreads))
                    exportThreads = Math.Max(1, inlineExportThreads);
                else if (args[i] == "--export-kiai-data" && i + 1 < args.Length)
                    kiaiExportDirectory = args[i + 1];
                else if (args[i].StartsWith("--export-kiai-data=", StringComparison.Ordinal))
                    kiaiExportDirectory = args[i]["--export-kiai-data=".Length..];
                else if (args[i] == "--dump-beat-train" && i + 1 < args.Length)
                    dumpBeatTrainDirectory = args[i + 1];
                else if (args[i].StartsWith("--dump-beat-train=", StringComparison.Ordinal))
                    dumpBeatTrainDirectory = args[i]["--dump-beat-train=".Length..];
                else if (args[i] == "--dump-beat-eval" && i + 1 < args.Length)
                    dumpBeatEvalDirectory = args[i + 1];
                else if (args[i].StartsWith("--dump-beat-eval=", StringComparison.Ordinal))
                    dumpBeatEvalDirectory = args[i]["--dump-beat-eval=".Length..];
                else if (args[i] == "--names-filter" && i + 1 < args.Length)
                    beatNamesFilterPath = args[i + 1];
                else if (args[i].StartsWith("--names-filter=", StringComparison.Ordinal))
                    beatNamesFilterPath = args[i]["--names-filter=".Length..];
                else if (args[i] == "--eval-bpm" && i + 1 < args.Length)
                    bpmEvalDirectory = args[i + 1];
                else if (args[i].StartsWith("--eval-bpm=", StringComparison.Ordinal))
                    bpmEvalDirectory = args[i]["--eval-bpm=".Length..];
                else if (args[i] == "--bpm-labels" && i + 1 < args.Length)
                    bpmLabelDirectory = args[i + 1];
                else if (args[i].StartsWith("--bpm-labels=", StringComparison.Ordinal))
                    bpmLabelDirectory = args[i]["--bpm-labels=".Length..];
                else if (args[i] == "--detect-bpm" && i + 1 < args.Length)
                    bpmDetectFile = args[i + 1];
                else if (args[i].StartsWith("--detect-bpm=", StringComparison.Ordinal))
                    bpmDetectFile = args[i]["--detect-bpm=".Length..];
                else if (args[i] == "--export-bpm-features" && i + 2 < args.Length)
                {
                    bpmFeatureManifestPath = args[i + 1];
                    bpmFeatureOutputPath = args[i + 2];
                    i += 2;
                }
                else if (args[i] == "--export-beatmap-bpm-features" && i + 2 < args.Length)
                {
                    beatmapFeatureDirectory = args[i + 1];
                    beatmapFeatureOutputPath = args[i + 2];
                    i += 2;
                }
                else if (args[i] == "--eval-user-bpm" && i + 2 < args.Length)
                {
                    bpmUserEvalManifestPath = args[i + 1];
                    bpmUserEvalReportPath = args[i + 2];
                    i += 2;
                }
                else if (args[i] == "--scan-user-phase" && i + 2 < args.Length)
                {
                    phaseScanManifestPath = args[i + 1];
                    phaseScanOutputPath = args[i + 2];
                    i += 2;
                }
                else if (args[i] == "--eval-bpm-features" && i + 2 < args.Length)
                {
                    bpmFeatureEvalPath = args[i + 1];
                    bpmFeatureEvalReportPath = args[i + 2];
                    i += 2;
                }
                else if (args[i] == "--comments" && i + 2 < args.Length)
                    commentProbe = args.Skip(i + 1).Take(args.Length - i - 1).ToArray();
                else if (args[i] == "--diagnostics")
                    musicPlayer.DebugMode.Value = true;
            }

            if (trainingDirectory is not null)
            {
                string full = Path.GetFullPath(trainingDirectory);
                trainingReportPath = Path.Combine(Path.GetDirectoryName(full) ?? ".", "beatmap-training-report.txt");
            }
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            // Register the playback engine before the screen stack, so every screen can
            // resolve it. The beat-sync provider is cached one level deeper (see
            // BeatSyncProviderContainer) so it shadows OsuGameBase's beatmap-backed one.
            Content.Add(musicPlayer);
            Content.Add(new BeatSyncProviderContainer(beatSyncProvider,
                screenStack = new ScreenStack { RelativeSizeAxes = Axes.Both }));

            // Added last so toasts and the history overlay draw above the whole screen stack.
            // 通知抽屉（osu! 官方 NotificationOverlay）从顶栏下沿开始展开：它本身是贴窗口右缘的
            // 320px 全高面板，这里让出顶栏高度，抽屉打开时顶栏（包括通知按钮）仍可点击，再点一次即可收起。
            Content.Add(new Container
            {
                RelativeSizeAxes = Axes.Both,
                Padding = new MarginPadding { Top = UiLayout.TopBarHeight },
                Child = notifications,
            });
            Content.Add(dialogs);

            // 右下角帧率：直接复用 osu! 本体的 FPSCounter（Anchor.BottomRight + 边距 5，与 osu! 一致），
            // 它自己读 OsuSetting.ShowFpsDisplay 控制显隐，并显示 FPS 与帧时间，不再另造一个计数器。
            // 挂在缩放容器之外（Add 而不是 Content.Add），边距与字号保持固定像素，不随界面缩放变形。
            // 显隐由设置页「图形 → 显示帧率」控制，见 LoadComplete 里对 ShowFps 的同步。
            Add(new FPSCounter
            {
                Anchor = Anchor.BottomRight,
                Origin = Anchor.BottomRight,
                Margin = new MarginPadding(5),
            });
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            defaultLogLevel = Logger.Level;
            musicPlayer.DebugMode.BindValueChanged(e => applyDiagnostics(e.NewValue), true);

            // 帧率计数器显隐：设置页「图形 → 显示帧率」写 MusicPlayer.ShowFps，
            // 这里同步给 osu! 的配置项（FPSCounter 自己读它控制显隐），与 FemboyTest 的做法一致。
            LocalConfig.SetValue(OsuSetting.ShowFpsDisplay, musicPlayer.ShowFps.Value);
            musicPlayer.ShowFps.BindValueChanged(e => LocalConfig.SetValue(OsuSetting.ShowFpsDisplay, e.NewValue));

            // 任何用 Error 级记录的失败都会变成一条通知：既进"通知"面板的历史，也立刻弹一个 toast。
            NotificationCenter.Hook();
            NotificationCenter.Posted += showErrorToast;

            // 隐藏系统光标，只保留 osu! 自己画的那一只（GlobalCursorDisplay 由 OsuGameBase 提供）。
            // 用 |= 而不是 =：CursorState 是标志位枚举，避免覆盖宿主已设的其它状态。
            if (Window is not null)
                Window.CursorState |= CursorState.Hidden;

            // 训练/评测模式：BASS 此时已由音频管理器初始化好，跑完直接把进程退掉。
            if (commentProbe is not null)
            {
                _ = runCommentsProbeAsync();
                return;
            }

            if (bpmDetectFile is not null)
            {
                _ = runDetectBpmAsync();
                return;
            }

            if (beatmapFeatureDirectory is not null && beatmapFeatureOutputPath is not null)
            {
                runWithStatus("谱面 BPM 特征导出失败",
                    p => BeatmapTraining.ExportBeatmapBpmFeaturesAsync(
                        beatmapFeatureDirectory!, beatmapFeatureOutputPath!, trainingThreads, p),
                    "正在导出谱面 BPM 特征…", "导出完成，正在退出…");
                return;
            }

            if (bpmFeatureManifestPath is not null && bpmFeatureOutputPath is not null)
            {
                runWithStatus("BPM 原生特征导出失败",
                    p => BeatmapTraining.ExportBpmFeaturesAsync(bpmFeatureManifestPath!, bpmFeatureOutputPath!,
                        exportThreads, p),
                    "正在导出 BPM 特征…", "导出完成，正在退出…");
                return;
            }

            if (phaseScanManifestPath is not null && phaseScanOutputPath is not null)
            {
                runWithStatus("用户首拍相位诊断失败",
                    p => BeatmapTraining.ExportPhaseScanAsync(phaseScanManifestPath!, phaseScanOutputPath!, evalThreads),
                    "正在扫描首拍相位…", "诊断完成，正在退出…");
                return;
            }

            if (bpmUserEvalManifestPath is not null && bpmUserEvalReportPath is not null)
            {
                runWithStatus("用户 BPM 端到端评测失败",
                    p => BeatmapTraining.EvaluateUserBpmAsync(bpmUserEvalManifestPath!, bpmUserEvalReportPath!, evalThreads, p,
                        trainingOnnx),
                    "正在评测 BPM 模型…", "评测完成，正在退出…");
                return;
            }

            if (bpmFeatureEvalPath is not null && bpmFeatureEvalReportPath is not null)
            {
                _ = runBpmFeatureEvalAsync();
                return;
            }

            if (bpmEvalDirectory is not null)
            {
                runWithStatus("BPM 评测失败",
                    p => BeatmapTraining.EvaluateBpmAsync(
                        bpmEvalDirectory!, bpmLabelDirectory,
                        Path.Combine(Environment.CurrentDirectory, "bpm-eval-report.txt"), evalThreads, p),
                    "正在评测 BPM 模型…", "评测完成，正在退出…");
                return;
            }

            if (trainingDirectory is not null)
            {
                if (kiaiExportDirectory is not null)
                    _ = runKiaiExportAsync();
                else if (dumpBeatTrainDirectory is not null || dumpBeatEvalDirectory is not null)
                    _ = runBeatDumpAsync();
                else
                {
                    // 以前这里直接 return，窗口既没推 Screen 也没画东西，整个训练过程是一块全黑；
                    // 现在推一张状态卡显示进度、ETA 与机器负载。
                    runWithStatus("训练失败",
                        p => BeatmapTraining.RunAsync(trainingDirectory!, trainingReportPath!, trainingOnnx, trainingThreads, p));
                }

                return;
            }

            screenStack.Push(new MainScreen());
        }

        /// <summary>
        /// 批量任务统一外壳（训练 / 评测 / 特征导出）：推状态卡、跑任务，成功失败都先把结果留在卡上再退出。
        /// 这些分支以前都是「什么都不画、跑完就关」，看起来就是一块全黑。
        /// </summary>
        private void runWithStatus(string failureLabel, Func<TrainingProgress, Task<string>> work,
                                   string title = "正在训练 BPM 检测模型…", string doneTitle = "训练完成，正在退出…")
        {
            screenStack.Push(new TrainingStatusScreen(trainingProgress, title, doneTitle));
            _ = runBatchAsync(failureLabel, work);
        }

        private async Task runBatchAsync(string failureLabel, Func<TrainingProgress, Task<string>> work)
        {
            bool success = false;

            try
            {
                string report = await work(trainingProgress).ConfigureAwait(false);
                Console.WriteLine(report);
                Console.Out.Flush();
                success = true;
            }
            catch (Exception e)
            {
                trainingProgress.Fail(e.Message);
                Console.Error.WriteLine($"{failureLabel}：{e}");
                Console.Error.Flush();
            }
            finally
            {
                trainingProgress.Finish();

                // 停留时间够读完最后一屏：成功 2.5s（看到 302/302），失败 6s（看清原因）。
                await Task.Delay(success ? 2500 : 6000).ConfigureAwait(false);
                Schedule(() => Host.Exit());
            }
        }

        /// <summary>通知自身如果再记 Error 日志就会无限递归（toast → 日志 → toast），用这个挡住。</summary>
        private bool postingErrorToast;

        private void showErrorToast(NotificationCenter.Entry entry)
        {
            // 事件可能来自任意线程，必须回到更新线程再碰 Drawable。
            Schedule(() =>
            {
                if (postingErrorToast)
                    return;

                postingErrorToast = true;

                try
                {
                    notifications.Post(new SimpleErrorNotification
                    {
                        Text = $"[{entry.Source}] {entry.Message}",
                    });
                }
                finally
                {
                    postingErrorToast = false;
                }
            });
        }

        protected override void Dispose(bool isDisposing)
        {
            NotificationCenter.Posted -= showErrorToast;
            base.Dispose(isDisposing);
        }

        /// <summary>诊断快照间隔（毫秒）。</summary>
        private const double diagnostics_snapshot_interval_ms = 2000;

        /// <summary>开启调试模式前的日志级别，关闭时恢复。</summary>
        private LogLevel defaultLogLevel = LogLevel.Verbose;

        private ScheduledDelegate? diagnosticsSnapshot;

        /// <summary>当前是否已应用诊断模式，仅用于避免重复写日志。</summary>
        private bool diagnosticsEnabled;

        /// <summary>
        /// 超级诊断模式（设置页「调试模式」开关，或启动参数 <c>--diagnostics</c>）：
        ///   · <see cref="Logger.Level"/> 调到最详细的 <see cref="LogLevel.Debug"/>（全量日志）；
        ///   · <c>Host.PerformanceLogging</c> 打开各线程的性能分析（帧耗时 / GC 暂停），
        ///     同时打开 <c>DebugUtils.LogPerformanceIssues</c>（性能异常时自动写日志）；
        ///   · <see cref="FrameStatistics"/> = Full，显示 osu! 原生的性能叠加层（Ctrl+F11 同款），
        ///     直接看到 input / update / audio / draw 四个线程各自的帧率与帧时间曲线；
        ///   · 每 2 秒把全局统计（含 Bass CPU%）与各线程帧率、GC、内存写进 <c>performance.log</c>，
        ///     复盘时能把日志对到具体时间点。
        /// </summary>
        private void applyDiagnostics(bool enabled)
        {
            if (enabled)
            {
                Logger.Level = LogLevel.Debug;
                Host.PerformanceLogging.Value = true;
                FrameStatistics.Value = FrameStatisticsMode.Full;

                diagnosticsSnapshot ??= Scheduler.AddDelayed(logDiagnosticsSnapshot, diagnostics_snapshot_interval_ms, true);
            }
            else
            {
                Logger.Level = defaultLogLevel;
                Host.PerformanceLogging.Value = false;
                FrameStatistics.Value = FrameStatisticsMode.None;

                diagnosticsSnapshot?.Cancel();
                diagnosticsSnapshot = null;
            }

            if (enabled != diagnosticsEnabled)
            {
                diagnosticsEnabled = enabled;

                Logger.Log($"[诊断] 调试模式已{(enabled ? "开启" : "关闭")}：全量日志 + 性能分析 + 性能叠加层"
                           + (enabled ? $" + 每 {diagnostics_snapshot_interval_ms / 1000:0}s 线程/GC 快照" : string.Empty),
                    LoggingTarget.Performance);
            }
        }

        private void logDiagnosticsSnapshot()
        {
            // 全局统计（Bass CPU% 等）由框架维护，直接落到 performance.log。
            GlobalStatistics.OutputToLog();

            foreach (GameThread thread in Host.Threads)
            {
                Logger.Log($"[诊断] {thread.Name,-6} 线程：{thread.Clock.FramesPerSecond,6:0} fps／帧间隔 {thread.Clock.ElapsedFrameTime,6:0.00} ms",
                    LoggingTarget.Performance);
            }

            using var process = System.Diagnostics.Process.GetCurrentProcess();
            process.Refresh();

            Logger.Log($"[诊断] 工作集 {process.WorkingSet64 / 1024.0 / 1024.0:0} MB／"
                       + $"托管堆 {GC.GetTotalMemory(false) / 1024.0 / 1024.0:0} MB／"
                       + $"GC Gen0={GC.CollectionCount(0)} Gen1={GC.CollectionCount(1)} Gen2={GC.CollectionCount(2)}",
                LoggingTarget.Performance);
        }

        private async Task runCommentsProbeAsync()
        {
            try
            {
                string hash = commentProbe![0];
                long mixSongId = long.Parse(commentProbe[1], System.Globalization.CultureInfo.InvariantCulture);
                string name = commentProbe.Length > 2 ? commentProbe[2] : string.Empty;

                var song = new SongInfo(hash, name, string.Empty, string.Empty, 0, mixSongId);
                (int total, List<SongComment> items) =
                    await musicPlayer.FetchCommentsAsync(song, 1).ConfigureAwait(false);

                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"# 评论诊断：hash={hash} mixsongid={mixSongId}");
                sb.AppendLine($"总数 {total}，本页 {items.Count} 条");

                foreach (SongComment c in items)
                {
                    sb.AppendLine($"- {c.UserName}（{c.MetaText}）♥{c.LikeCount}");
                    sb.AppendLine($"  {c.Content}");

                    if (c.IsReply)
                        sb.AppendLine($"  回复 @{c.ReplyToUser}：{c.ReplyToContent}");
                }

                Console.WriteLine(sb.ToString());
                Console.Out.Flush();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"评论诊断失败：{e}");
                Console.Error.Flush();
            }
            finally
            {
                Schedule(() => Host.Exit());
            }
        }

        private async Task runDetectBpmAsync()
        {
            try
            {
                string report = await BeatmapTraining.DetectBpmAsync(bpmDetectFile!).ConfigureAwait(false);
                Console.WriteLine(report);
                Console.Out.Flush();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"单曲 BPM 推理失败：{e}");
                Console.Error.Flush();
            }
            finally
            {
                Schedule(() => Host.Exit());
            }
        }

        private async Task runBpmFeatureEvalAsync()
        {
            try
            {
                string summary = await BeatmapTraining.EvaluateBpmFeaturesAsync(
                    bpmFeatureEvalPath!, bpmFeatureEvalReportPath!).ConfigureAwait(false);
                Console.WriteLine(summary);
                Console.Out.Flush();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"C# 原生特征评测失败：{e}");
                Console.Error.Flush();
            }
            finally
            {
                Schedule(() => Host.Exit());
            }
        }

        private async Task runKiaiExportAsync()
        {
            try
            {
                string summary = await BeatmapTraining.ExportKiaiDataAsync(trainingDirectory!, kiaiExportDirectory!).ConfigureAwait(false);
                Console.WriteLine(summary);
                Console.Out.Flush();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"kiai 特征导出失败：{e}");
                Console.Error.Flush();
            }
            finally
            {
                Schedule(() => Host.Exit());
            }
        }

        private async Task runBeatDumpAsync()
        {
            try
            {
                string summary = await BeatmapTraining.ExportBeatFeaturesAsync(
                    trainingDirectory!,
                    dumpBeatTrainDirectory ?? dumpBeatEvalDirectory!,
                    evalGrid: dumpBeatEvalDirectory is not null,
                    beatNamesFilterPath).ConfigureAwait(false);
                Console.WriteLine(summary);
                Console.Out.Flush();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"拍特征导出失败：{e}");
                Console.Error.Flush();
            }
            finally
            {
                Schedule(() => Host.Exit());
            }
        }
    }
}
