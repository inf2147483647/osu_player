using ManagedBass;
using NAudio.Wave;

namespace OsuPlayer.Game.Music.Recognition
{
    /// <summary>
    /// 听歌识曲的三种取样方式：麦克风、电脑正在播放的声音（WASAPI 回环）、本地音频文件。
    /// 三者都统一转成酷狗指纹接口要求的 8kHz 单声道 16bit 小端 PCM，
    /// 长度按 <see cref="RecognitionDuration"/>（10 秒）；本地文件只取开头 10 秒。
    /// </summary>
    public static class AudioCapture
    {
        /// <summary>指纹接口要求的采样率。</summary>
        public const int RecognitionSampleRate = 8000;

        /// <summary>取样时长：本地文件截取前 10 秒，麦克风 / 回环也录这么久。</summary>
        public static readonly TimeSpan RecognitionDuration = TimeSpan.FromSeconds(10);

        /// <summary>录音采样率。设备普遍支持 44.1k，取完再自己降到 8k。</summary>
        private const int capture_sample_rate = 44100;

        /// <summary>录一段麦克风；返回 8kHz 单声道 16bit PCM。</summary>
        public static async Task<byte[]> RecordMicrophoneAsync(TimeSpan duration, CancellationToken cancellationToken = default)
        {
            // 已经初始化过时 RecordInit 会报 Already，属于正常情况（上一轮录音留下的设备）。
            if (!Bass.RecordInit(-1) && Bass.LastError != Errors.Already)
                throw new InvalidOperationException($"没有可用的录音设备（BASS error {Bass.LastError}）。");

            // 不传回调：BASS 会把录到的数据攒在录音通道里，由 ChannelGetData 拉取。
            int handle = Bass.RecordStart(capture_sample_rate, 1, BassFlags.Default, null);

            if (handle == 0)
            {
                Bass.RecordFree();
                throw new InvalidOperationException($"无法开始录音（BASS error {Bass.LastError}）。");
            }

            var captured = new List<float>((int)(capture_sample_rate * duration.TotalSeconds) + capture_sample_rate);
            var buffer = new short[4096];

            try
            {
                var deadline = DateTime.UtcNow + duration;

                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int read = Bass.ChannelGetData(handle, buffer, buffer.Length * sizeof(short));

                    if (read > 0)
                    {
                        int count = read / sizeof(short);

                        for (int i = 0; i < count; i++)
                            captured.Add(buffer[i] / 32768f);
                    }

                    await Task.Delay(40, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                // 必须先停掉录音通道，RecordFree 在录音中会返回 BUSY。
                Bass.ChannelStop(handle);
                Bass.RecordFree();
            }

            return toRecognitionPcm(captured.ToArray(), captured.Count, 1, capture_sample_rate);
        }

        /// <summary>
        /// 录一段「电脑正在播放的声音」：WASAPI 回环设备直接拿输出混音，
        /// 不需要开「立体声混音」，也不受麦克风环境噪声影响。返回 8kHz 单声道 16bit PCM。
        /// 用 NAudio 而不是 BASS 的 WASAPI 插件：随 osu! 一起落地的 basswasapi 只有 2.4.4，
        /// 打开回环设备一律返回 NotAvailable（不等同 BASS 核心版本），NAudio 直接走 COM 没有这个坑。
        /// </summary>
        public static async Task<byte[]> RecordSystemAudioAsync(TimeSpan duration, CancellationToken cancellationToken = default)
        {
            using var capture = new WasapiLoopbackCapture();

            NAudio.Wave.WaveFormat format = capture.WaveFormat;
            int rate = format.SampleRate;
            int channels = Math.Max(1, format.Channels);

            var gate = new object();
            var captured = new List<float>((int)(rate * duration.TotalSeconds) * channels + rate);

            void onData(object? _, WaveInEventArgs e)
            {
                // 回环的格式是 IEEE float（个别驱动会给 16bit PCM），两种都按交错样本收。
                if (format.Encoding == WaveFormatEncoding.IeeeFloat)
                {
                    int count = e.BytesRecorded / sizeof(float);

                    lock (gate)
                    {
                        for (int i = 0; i < count; i++)
                            captured.Add(BitConverter.ToSingle(e.Buffer, i * sizeof(float)));
                    }
                }
                else
                {
                    int count = e.BytesRecorded / sizeof(short);

                    lock (gate)
                    {
                        for (int i = 0; i < count; i++)
                            captured.Add(BitConverter.ToInt16(e.Buffer, i * sizeof(short)) / 32768f);
                    }
                }
            }

            capture.DataAvailable += onData;
            capture.StartRecording();

            try
            {
                var deadline = DateTime.UtcNow + duration;

                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                capture.StopRecording();
                capture.DataAvailable -= onData;
            }

            float[] samples;

            lock (gate)
                samples = captured.ToArray();

            if (samples.Length == 0)
                throw new InvalidOperationException("没有抓到系统声音：电脑当前可能没有在播放任何音频。");

            return toRecognitionPcm(samples, samples.Length, channels, rate);
        }

        /// <summary>读取本地音频文件开头 <paramref name="duration"/> 秒并转成识别格式。</summary>
        public static byte[] ReadFileHead(string path, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            int handle = Bass.CreateStream(path, 0, 0, BassFlags.Decode | BassFlags.Float);

            if (handle == 0)
                throw new InvalidOperationException($"BASS 无法解码这个文件（error {Bass.LastError}）。");

            try
            {
                Bass.ChannelGetInfo(handle, out ChannelInfo info);

                int rate = Math.Max(1, info.Frequency);
                int channels = Math.Max(1, info.Channels);
                int frames = (int)(rate * duration.TotalSeconds);

                cancellationToken.ThrowIfCancellationRequested();

                var buffer = new float[frames * channels];
                int read = Bass.ChannelGetData(handle, buffer, buffer.Length * sizeof(float));

                return toRecognitionPcm(buffer, Math.Max(0, read) / sizeof(float), channels, rate);
            }
            finally
            {
                Bass.StreamFree(handle);
            }
        }

        /// <summary>
        /// 交错 float PCM → 8kHz 单声道 16bit 小端，做法对齐 EchoMusic/native/echo-audio-capture：
        /// 下混用算术平均，重采样走带限插值，s16 编码四舍五入且正负分别按 32767 / 32768 缩放。
        /// 线性插值在这里是不够的：44.1k → 8k 时 4kHz 以上的内容会整个镜像折回 0–4k，
        /// 指纹对不上。EchoMusic 用 rubato 的 FFT 重采样器，这里用等价的 windowed-sinc。
        /// </summary>
        private static byte[] toRecognitionPcm(float[] interleaved, int sampleCount, int channels, int sampleRate)
        {
            if (sampleCount <= 0)
                return [];

            int frames = channels <= 1 ? sampleCount : sampleCount / channels;
            var mono = new float[frames];

            for (int frame = 0; frame < frames; frame++)
            {
                float sum = 0;

                for (int channel = 0; channel < channels; channel++)
                    sum += interleaved[frame * channels + channel];

                mono[frame] = sum / channels;
            }

            float[] resampled = resampleBandLimited(mono, sampleRate, RecognitionSampleRate);
            var pcm = new byte[resampled.Length * 2];

            for (int i = 0; i < resampled.Length; i++)
            {
                float clamped = Math.Clamp(resampled[i], -1f, 1f);

                // 与 EchoMusic 的 encode 完全一致：四舍五入，负半轴按 32768、正半轴按 32767。
                short sample = (short)Math.Round(clamped < 0 ? clamped * 32768f : clamped * 32767f);

                pcm[i * 2] = (byte)(sample & 0xFF);
                pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }

            return pcm;
        }

        /// <summary>
        /// 多相 windowed-sinc 重采样：每 512 个分数相位预计算一组权重，运行时只做乘加；
        /// 降采样时截止频率压到输出 Nyquist（对应 rubato 的抗混叠），并逐相位归一化直流增益。
        /// 对称核的群延迟落在窗口中心，采样点按中心对齐即可，不需要像 rubato 那样裁掉 output_delay。
        /// </summary>
        private static float[] resampleBandLimited(float[] input, int inputRate, int outputRate)
        {
            if (inputRate == outputRate || input.Length == 0)
                return input;

            const int phases = 512;
            const int halfTaps = 16;

            double ratio = (double)inputRate / outputRate;
            double cutoff = 0.5 * Math.Min(1.0, (double)outputRate / inputRate);
            int width = (int)Math.Ceiling(halfTaps * Math.Max(1.0, ratio));
            int taps = 2 * width + 1;

            var table = new float[phases * taps];

            for (int p = 0; p < phases; p++)
            {
                double fraction = (double)p / phases;
                double sum = 0;
                int offset = p * taps;

                for (int k = -width; k <= width; k++)
                {
                    double distance = k - fraction;
                    double taper = Math.Abs(distance) <= width ? 0.5 + 0.5 * Math.Cos(Math.PI * distance / width) : 0;
                    double value = 2 * cutoff * sinc(2 * cutoff * distance) * taper;

                    table[offset + k + width] = (float)value;
                    sum += value;
                }

                if (Math.Abs(sum) > 1e-12)
                {
                    for (int k = -width; k <= width; k++)
                        table[offset + k + width] /= (float)sum;
                }
            }

            // 输出帧数与 EchoMusic 的 expected_frames 一致：四舍五入而不是直接截断。
            int outputLength = (int)(((long)input.Length * outputRate + inputRate / 2) / inputRate);
            var output = new float[outputLength];

            for (int i = 0; i < outputLength; i++)
            {
                double position = i * ratio;
                int centre = (int)Math.Floor(position);
                int phase = Math.Min(phases - 1, (int)((position - centre) * phases));
                int offset = phase * taps;

                float accumulator = 0;

                for (int k = -width; k <= width; k++)
                {
                    int index = centre + k;

                    if ((uint)index < (uint)input.Length)
                        accumulator += input[index] * table[offset + k + width];
                }

                output[i] = accumulator;
            }

            return output;
        }

        private static double sinc(double x)
            => Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
    }
}
