using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using OsuPlayer.Game.Logging;
using OsuPlayer.Game.Music;

namespace OsuPlayer.Game.Integrations
{
    /// <summary>
    /// 把当前歌词行推送给 ClassIsland 的歌词前置插件 LycheeLib。
    ///
    /// <para>LycheeLib 的 <c>LycheeLib.Interface</c>（<c>Rendezvous</c> / <c>ILycheeLyrics</c>）只能在
    /// ClassIsland 进程内使用；本播放器是独立进程，接的是它上游的「LyricsIsland 协议」——
    /// BetterNCM / SimMusic 等播放器就是这么喂数据给 LycheeLib 的：</para>
    /// <list type="bullet">
    /// <item>向 <c>http://127.0.0.1:50063/component/lyrics/lyrics/</c> POST 一段 JSON；</item>
    /// <item>字段 <c>lyric</c> 是主歌词，<c>extra</c> 是次要歌词（本播放器没有翻译行，留空）。</item>
    /// </list>
    ///
    /// <para>LycheeLib 收到后走 <c>Rendezvous.OnLyricsChanged</c>，于是 ClassIsland 上所有歌词组件
    /// （ExtraIsland / LyricIsland 等）都会显示本播放器正在唱的那一句。</para>
    ///
    /// <para>只在歌词行真正变化时发一条；发送走独立线程，网络再慢也不会让界面掉帧。
    /// ClassIsland 没开时连接被拒，属于正常情况——只在「连上 / 断开」的转折点各记一条日志。</para>
    /// </summary>
    public partial class LycheeLibBridge : Component
    {
        /// <summary>LycheeLib 里 LyricsIsland 适配器的默认端口。</summary>
        private const int default_port = 50063;

        /// <summary>单次推送的超时（本机回环，1 秒足够；挂了也不该拖住后续歌词）。</summary>
        private static readonly TimeSpan request_timeout = TimeSpan.FromSeconds(1);

        /// <summary>
        /// 端口固定取 LycheeLib 的默认值；如果用户在 LycheeLib 设置页改过端口，
        /// 用环境变量 <c>OSUPLAYER_LYCHEELIB_PORT</c> 覆盖。
        /// </summary>
        private static readonly int port = resolvePort();

        private static string endpoint => $"http://127.0.0.1:{port}/component/lyrics/lyrics/";

        [Resolved]
        private MusicPlayer player { get; set; } = null!;

        /// <summary>当前曲目的镜像（切歌时清空 ClassIsland 上的歌词，免得接着显示上一首的末行）。</summary>
        private readonly IBindable<SongInfo?> songMirror = new Bindable<SongInfo?>();

        /// <summary>当前歌词行的镜像（同样是镜像一份，释放时能干净解绑）。</summary>
        private readonly IBindable<int> lyricIndexMirror = new BindableInt(-1);

        /// <summary>
        /// 推送用客户端。<c>UseProxy = false</c> 是必须的：系统挂了代理（Clash 之类）时，
        /// 默认客户端会把回环地址也丢给代理，ClassIsland 明明开着却等满超时。
        /// </summary>
        private readonly HttpClient client = new(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
        })
        {
            Timeout = request_timeout,
        };

        /// <summary>有待发送的新歌词（null 表示没有）。只保留最新一条，写得慢时旧的直接丢掉。</summary>
        private volatile string? pendingLyric;

        private readonly SemaphoreSlim pendingSignal = new(0);

        /// <summary>最近一次发送是否成功过；null = 还没发过。用来把日志压到「连上 / 断开」的转折点。</summary>
        private bool? reachable;

        /// <summary>最近一次真正排进队列的歌词；同一句不再重复发（ClassIsland 那边不会有变化）。</summary>
        private string? queuedLyric;

        /// <summary>
        /// 上一次看到的曲目 id。用来区分「切歌」与「同一首歌换了别的字段」——
        /// 手动改 timing 会以 <c>current with { Timing = … }</c> 重建同一个曲目对象，
        /// 那不是切歌，歌词不该被清掉。
        /// </summary>
        private string? lastSongHash;

        private volatile bool disposed;

        private Thread? worker;

        [BackgroundDependencyLoader]
        private void load()
        {
            songMirror.BindTo(player.CurrentSong);
            songMirror.BindValueChanged(e =>
            {
                string? hash = e.NewValue?.Hash;

                if (string.Equals(hash, lastSongHash, StringComparison.OrdinalIgnoreCase))
                    return;

                lastSongHash = hash;

                // 切歌瞬间歌词列表还是上一首的，先清空；新歌词到了会再推一次。
                pushLyric(string.Empty);
            });

            lyricIndexMirror.BindTo(player.ActiveLyricIndex);
            lyricIndexMirror.BindValueChanged(_ => pushCurrentLyric());

            // 歌词比当前行更晚到达（点歌 → 拿到歌词 → 索引停在 -1）：列表一填好就补推一次。
            player.Lyrics.BindCollectionChanged((_, _) => pushCurrentLyric());

            player.ClassIslandLyrics.BindValueChanged(e =>
            {
                if (e.NewValue)
                    pushCurrentLyric();
                else
                    pushLyric(string.Empty);
            }, true);
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            worker = new Thread(run)
            {
                IsBackground = true,
                Name = "lycheelib-bridge",
            };

            worker.Start();
        }

        /// <summary>把播放位置对应的那句歌词排进发送队列。</summary>
        private void pushCurrentLyric()
        {
            if (disposed || !player.ClassIslandLyrics.Value)
                return;

            int index = player.ActiveLyricIndex.Value;

            pushLyric(index >= 0 && index < player.Lyrics.Count ? player.Lyrics[index].Text : string.Empty);
        }

        private void pushLyric(string text)
        {
            if (disposed || !player.ClassIslandLyrics.Value)
                return;

            // 同一句不重发：歌词列表重填、索引来回跳（同一句被连续命中）都不再打扰 ClassIsland。
            if (string.Equals(text, queuedLyric, StringComparison.Ordinal))
                return;

            queuedLyric = text;
            pendingLyric = text;
            pendingSignal.Release();
        }

        private void run()
        {
            while (!disposed)
            {
                try
                {
                    // 半秒醒来一次，只为能及时看到 disposed（正常路径靠信号量唤醒）。
                    pendingSignal.Wait(500);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                string? text = pendingLyric;
                pendingLyric = null;

                if (text is null || disposed)
                    continue;

                send(text);
            }
        }

        private void send(string text)
        {
            try
            {
                string body = new JObject
                {
                    ["lyric"] = text,
                    ["extra"] = string.Empty,
                }.ToString(Formatting.None);

                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using HttpResponseMessage response = client.PostAsync(endpoint, content).GetAwaiter().GetResult();

                if (response.IsSuccessStatusCode)
                    reportReachable();
                else
                    reportUnreachable($"LycheeLib 返回 {(int)response.StatusCode}");
            }
            catch (Exception e)
            {
                reportUnreachable(e.Message);
            }
        }

        private void reportReachable()
        {
            if (reachable == true)
                return;

            reachable = true;
            AppLog.Player.Add($"已接上 ClassIsland 的 LycheeLib（127.0.0.1:{port}），歌词开始同步", LogLevel.Important);
        }

        private void reportUnreachable(string reason)
        {
            if (reachable == false)
                return;

            reachable = false;
            AppLog.Player.Add($"LycheeLib 未响应（{reason}）；ClassIsland 没开或端口不是 {port} 时属正常，"
                              + "下次歌词变化会自动重试");
        }

        private static int resolvePort()
        {
            string? overridden = Environment.GetEnvironmentVariable("OSUPLAYER_LYCHEELIB_PORT");

            return int.TryParse(overridden, out int value) && value is > 0 and <= 65535 ? value : default_port;
        }

        protected override void Dispose(bool isDisposing)
        {
            disposed = true;

            songMirror.UnbindAll();
            lyricIndexMirror.UnbindAll();

            try
            {
                pendingSignal.Release();
            }
            catch
            {
                // 信号量已释放完毕时忽略。
            }

            // 后台线程最多 500ms 后自行退出（IsBackground 也不会拖住进程退出）。
            client.Dispose();

            base.Dispose(isDisposing);
        }
    }
}
