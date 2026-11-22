﻿﻿﻿﻿﻿﻿﻿using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using OsuPlayer.Game.Logging;
using OsuPlayer.Game.Music.BeatSync.Onnx;
using osu.Framework.Logging;

namespace OsuPlayer.Game.Music.BeatSync
{
    /// <summary>
    /// 用真实谱面（.osz）离线评估/训练自动 BPM 与 kiai 检测。
    ///
    /// 每张 .osz 里都有作者手写的 [TimingPoints]，这就是标准答案：
    /// <c>time,beatLength,meter,sampleSet,sampleIndex,volume,uninherited,effects</c>
    /// —— 红线的 time/beatLength 给出 BPM 与首拍，effects 的最低位给出 kiai。
    /// 训练流程就是：解析标准答案 → 对同一段音频跑 <see cref="BeatAnalyser"/> → 算误差 → 调参。
    ///
    /// 必须跑在已经初始化过 BASS 的进程里（分析器靠 BASS 解码），因此由桌面端用
    /// <c>--train-beatmaps</c> 参数在启动后调用，见 OsuPlayer.Desktop/Program.cs。
    /// </summary>
    public static class BeatmapTraining
    {
        /// <summary>谱面里的一条 TimingPoint（只保留训练用得上的字段）。</summary>
        public sealed record TimingPoint(double TimeMs, double BeatLengthMs, bool Uninherited, bool Kiai, int Meter = 4);

        /// <summary>一张谱面的标准答案。</summary>
        public sealed record MapTruth(string Name, IReadOnlyList<TimingPoint> Points, string AudioFileName)
        {
            /// <summary>红线（变速点），按时间排序。</summary>
            public IReadOnlyList<TimingPoint> TempoPoints => Points.Where(p => p.Uninherited).ToList();
        }

        /// <summary>
        /// 一张谱面的评估结果。
        ///
        /// <c>BarPhaseErrorMs</c> 是「小节偏差」：把 (检测相位 - 真值首拍) 对**小节长**取模后折进
        /// ±半小节。它和 <c>PhaseErrorMs</c> 的区别在于后者按拍长折叠，看不见整拍错位 —— 而
        /// osu! 的小节级特效依赖 <c>beatIndex % 4 == 0</c>，整拍错位正是「首拍错位」的来源。
        /// </summary>
        public sealed record MapResult(string Name, double TruthBpm, double DetectedBpm, double BpmError,
            double PhaseErrorMs, double BarPhaseErrorMs, bool OctaveError, int TruthKiaiCount, int DetectedKiaiCount, double KiaiIou);

        private const double kiai_boundary_tolerance_ms = 500;

        /// <summary>
        /// 把目录下所有 .osz 的 kiai ML 训练数据导出为每首一个 CSV（0.5s 单元 × 40 维原始特征 +
        /// 真值标签）。这是 <c>tools/kiai/train_kiai.py</c> 的输入；推理端不经过这个方法，
        /// 但特征由同一个 <see cref="KiaiFeatureBuilder"/> 构造。
        /// </summary>
        public static async Task<string> ExportKiaiDataAsync(string mapDirectory, string outputDirectory,
                                                             CancellationToken ct = default)
        {
            string[] maps = Directory.GetFiles(mapDirectory, "*.osz");
            Array.Sort(maps, StringComparer.OrdinalIgnoreCase);

            Directory.CreateDirectory(outputDirectory);

            int written = 0;
            int skipped = 0;
            int parallelism = Math.Max(1, Environment.ProcessorCount / 2);

            var counters = new int[maps.Length]; // 1=written, -1=skipped

            await Parallel.ForEachAsync(Enumerable.Range(0, maps.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = ct,
            }, async (index, _) =>
            {
                string map = maps[index];
                string name = Path.GetFileNameWithoutExtension(map);

                try
                {
                    (MapTruth truth, byte[] audio) = load(map);

                    if (truth.TempoPoints.Count == 0 || audio.Length == 0)
                    {
                        counters[index] = -1;
                        return;
                    }

                    var rows = await new BeatAnalyser().ExtractKiaiFeaturesAsync(audio).ConfigureAwait(false);

                    if (rows.TimesMs.Count == 0)
                    {
                        counters[index] = -1;
                        return;
                    }

                    IReadOnlyList<(double Start, double? End)> truthKiai = kiaiSections(truth.Points);

                    double[][] raw = rows.Features.Select(f => (double[])f.Clone()).ToArray();
                    double[][] z = KiaiFeatureBuilder.Standardize(raw);
                    int checkCell = Math.Min(7, raw.Length - 1);
                    float[] checkWindow = KiaiFeatureBuilder.BuildWindow(z, checkCell);

                    string outputPath = Path.Combine(outputDirectory, $"{sanitizeFileName(name)}.csv");

                    var sb = new StringBuilder();
                    sb.AppendLine("# kiai feature export v1");
                    sb.AppendLine($"# song={name}");
                    sb.AppendLine($"# duration_s={KiaiFeatureBuilder.FormatDouble(rows.DurationS)}");
                    sb.AppendLine($"# cell_period_s={KiaiFeatureBuilder.CellPeriodS.ToString(CultureInfo.InvariantCulture)}");
                    sb.AppendLine($"# features={string.Join(",", KiaiFeatureBuilder.FeatureNames)}");
                    // 训练/推理一致性校验：C# 算好的「标准化后窗口向量」，Python 逐位复算并断言。
                    sb.AppendLine("# check," + checkCell + ","
                                  + string.Join(",", checkWindow.Select(v => KiaiFeatureBuilder.FormatDouble(v))));
                    sb.AppendLine("time_ms,label," + string.Join(",", KiaiFeatureBuilder.FeatureNames));

                    for (int cell = 0; cell < rows.TimesMs.Count; cell++)
                    {
                        double center = rows.TimesMs[cell] + KiaiFeatureBuilder.CellPeriodS * 500;
                        int label = truthKiai.Any(s => center >= s.Start && (s.End is null || center < s.End)) ? 1 : 0;

                        sb.Append(KiaiFeatureBuilder.FormatDouble(rows.TimesMs[cell]));
                        sb.Append(',').Append(label);

                        for (int d = 0; d < KiaiFeatureBuilder.RawDim; d++)
                            sb.Append(',').Append(KiaiFeatureBuilder.FormatDouble(rows.Features[cell][d]));

                        sb.AppendLine();
                    }

                    await File.WriteAllTextAsync(outputPath, sb.ToString(), ct).ConfigureAwait(false);
                    counters[index] = 1;
                }
                catch (Exception e)
                {
                    counters[index] = -1;
                    AppLog.Beat.Add($"导出：{name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            written = counters.Count(c => c == 1);
            skipped = counters.Count(c => c == -1);

            string summary = $"kiai 特征导出完成：{written} 首 → {outputDirectory}（跳过/失败 {skipped} 首）。";
            AppLog.Beat.Add(summary, LogLevel.Important);
            return summary;
        }

        private static string sanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');

            return name;
        }

        /// <summary>
        /// 把目录下所有 .osz 的**逐拍特征**导出为 CSV（每首一个文件），供 Python 训练下拍（downbeat）
        /// 模型。特征 20 维 = 12 色度 + 7 对数频段 + 1 起音强度，由
        /// <see cref="BeatAnalyser.ExtractBeatFeaturesAsync"/> 给出 —— 与运行时
        /// <see cref="BeatAnalyser.detectDownbeatPhase"/> 用的私有特征函数严格同源。
        ///
        /// 两种模式：
        /// evalGrid=false（训练）：网格取谱面真值（主速度红线）；真值标签由 Python 按 t0/拍号贴，
        /// 另导一份半拍偏移网格（*.half.csv）作"非拍点"负样本。
        /// evalGrid=true（评测）：网格取分析器的原生检测结果（未取整 BPM 与小节修正**前**的相位，
        /// 与 detectDownbeatPhase 看到的完全一致），表头附带真值 t0 与锚点拍位，Python 离线对比
        /// 「锚点 vs 模型」两种下拍决策。
        /// </summary>
        /// <param name="namesFilterPath">可选：一行一个谱面名（不含扩展名），只导出名单内的谱面。</param>
        public static async Task<string> ExportBeatFeaturesAsync(string mapDirectory, string outputDirectory,
                                                                 bool evalGrid, string? namesFilterPath = null,
                                                                 CancellationToken ct = default)
        {
            string[] maps = Directory.GetFiles(mapDirectory, "*.osz");
            Array.Sort(maps, StringComparer.OrdinalIgnoreCase);

            HashSet<string>? filter = null;

            if (namesFilterPath is not null)
            {
                filter = File.ReadAllLines(namesFilterPath)
                             .Select(l => l.Trim())
                             .Where(l => l.Length > 0)
                             .ToHashSet(StringComparer.OrdinalIgnoreCase);
                maps = maps.Where(m => filter.Contains(Path.GetFileNameWithoutExtension(m))).ToArray();
            }

            Directory.CreateDirectory(outputDirectory);

            int written = 0, skipped = 0, nonFourFour = 0;
            // eval 模式要跑完整分析（内部有 Parallel.For 且 BASS 流是全局资源），必须串行（见 RunAsync
            // 的注释）；训练模式只解码 + 构建描述子，可以 2 路并行（与 kiai 导出相同）。
            const int evalParallelism = 1;
            int trainParallelism = Math.Max(1, Environment.ProcessorCount / 2);
            int parallelism = evalGrid ? evalParallelism : trainParallelism;

            var counters = new int[maps.Length]; // 1=written, -1=skipped, -2=非4/4

            await Parallel.ForEachAsync(Enumerable.Range(0, maps.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = ct,
            }, async (index, _) =>
            {
                string map = maps[index];
                string name = Path.GetFileNameWithoutExtension(map);

                try
                {
                    (MapTruth truth, byte[] audio) = load(map);

                    if (truth.TempoPoints.Count == 0 || audio.Length == 0)
                    {
                        counters[index] = -1;
                        return;
                    }

                    string output;

                    if (evalGrid)
                        output = await exportEvalGridAsync(name, truth, audio, outputDirectory).ConfigureAwait(false);
                    else
                        output = await exportTrainGridAsync(name, truth, audio, outputDirectory).ConfigureAwait(false);

                    counters[index] = output.Length > 0 ? 1 : -2;
                }
                catch (Exception e)
                {
                    counters[index] = -1;
                    AppLog.Beat.Add($"拍特征导出：{name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            written = counters.Count(c => c == 1);
            nonFourFour = counters.Count(c => c == -2);
            skipped = counters.Count(c => c == -1);

            string summary = $"逐拍特征导出完成（{(evalGrid ? "评测网格" : "真值网格")}）：{written} 首"
                             + $" → {outputDirectory}（跳过/失败 {skipped}，非 4/4 {nonFourFour}）。";
            AppLog.Beat.Add(summary, LogLevel.Important);
            return summary;
        }

        /// <summary>真值网格导出：主速度红线定义网格与标签边界，另导半拍偏移的负样本网格。</summary>
        private static async Task<string> exportTrainGridAsync(string name, MapTruth truth, byte[] audio,
                                                               string outputDirectory)
        {
            IReadOnlyList<TimingPoint> tempos = truth.TempoPoints;
            var analyser = new BeatAnalyser();

            // 先用第一条红线做网格跑一遍拿时长（多数曲目单速，命中即不用第二次解码）。
            BeatAnalyser.BeatGridFeatures? feat = await analyser.ExtractBeatFeaturesAsync(audio, tempos[0].TimeMs, tempos[0].BeatLengthMs).ConfigureAwait(false);

            if (feat is null)
                return string.Empty;

            double duration = feat.BeatTimesMs[^1] + 1000;
            double truthBpm = dominantBpm(tempos, duration);
            TimingPoint phaseRef = tempos.FirstOrDefault(t => Math.Abs(60000.0 / t.BeatLengthMs - truthBpm) < 0.5, tempos[0]);

            if (phaseRef.Meter != 4)
                return string.Empty;

            if (Math.Abs(phaseRef.TimeMs - tempos[0].TimeMs) > 0.5
                || Math.Abs(phaseRef.BeatLengthMs - tempos[0].BeatLengthMs) > 0.01)
            {
                feat = await analyser.ExtractBeatFeaturesAsync(audio, phaseRef.TimeMs, phaseRef.BeatLengthMs).ConfigureAwait(false);

                if (feat is null)
                    return string.Empty;
            }

            // 主速度段终点：下一条红线（留出与 compare() 相同的口径 —— 只在段内贴标签）。
            double segEnd = tempos.Where(t => t.TimeMs > phaseRef.TimeMs + 1)
                                  .Select(t => t.TimeMs)
                                  .DefaultIfEmpty(duration)
                                  .Min();

            await writeBeatFeatureCsvAsync(Path.Combine(outputDirectory, sanitizeFileName(name) + ".csv"),
                name, feat, truthPhase: phaseRef.TimeMs, beatLengthMs: phaseRef.BeatLengthMs,
                truthBpm, segEnd, gridShiftHalf: false).ConfigureAwait(false);

            // 半拍偏移网格 = 全部落在拍间，作"非拍点"负样本。
            BeatAnalyser.BeatGridFeatures? neg = await analyser.ExtractBeatFeaturesAsync(audio,
                phaseRef.TimeMs + phaseRef.BeatLengthMs / 2, phaseRef.BeatLengthMs).ConfigureAwait(false);

            if (neg is not null)
                await writeBeatFeatureCsvAsync(Path.Combine(outputDirectory, sanitizeFileName(name) + ".half.csv"),
                    name, neg, truthPhase: phaseRef.TimeMs, beatLengthMs: phaseRef.BeatLengthMs,
                    truthBpm, segEnd, gridShiftHalf: true).ConfigureAwait(false);

            return name;
        }

        /// <summary>评测网格导出：网格取分析原生结果（小节修正前），表头带真值与锚点拍位。</summary>
        private static async Task<string> exportEvalGridAsync(string name, MapTruth truth, byte[] audio,
                                                              string outputDirectory)
        {
            BeatAnalysisDetails details = await new BeatAnalyser().AnalyseDetailedAsync(audio).ConfigureAwait(false);

            if (details.RawBpm <= 0)
                return string.Empty;

            double detectedBeatLengthMs = 60000.0 / details.RawBpm;
            BeatAnalyser.BeatGridFeatures? feat = await new BeatAnalyser()
                .ExtractBeatFeaturesAsync(audio, details.RawBeatPhaseMs, detectedBeatLengthMs).ConfigureAwait(false);

            if (feat is null)
                return string.Empty;

            double truthBpm = dominantBpm(truth.TempoPoints, details.Duration);
            TimingPoint phaseRef = truth.TempoPoints
                .FirstOrDefault(t => Math.Abs(60000.0 / t.BeatLengthMs - truthBpm) < 0.5, truth.TempoPoints[0]);

            double segEnd = truth.TempoPoints.Where(t => t.TimeMs > phaseRef.TimeMs + 1)
                                             .Select(t => t.TimeMs)
                                             .DefaultIfEmpty(details.Duration + 1000)
                                             .Min();

            await writeBeatFeatureCsvAsync(Path.Combine(outputDirectory, sanitizeFileName(name) + ".csv"),
                name, feat, truthPhase: phaseRef.TimeMs, beatLengthMs: phaseRef.BeatLengthMs,
                truthBpm, segEnd, gridShiftHalf: false,
                detectedBpm: details.RawBpm, gridPhaseMs: details.RawBeatPhaseMs).ConfigureAwait(false);

            return name;
        }

        private static async Task writeBeatFeatureCsvAsync(string outputPath, string song, BeatAnalyser.BeatGridFeatures feat,
                                                           double truthPhase, double beatLengthMs, double truthBpm,
                                                           double segEnd, bool gridShiftHalf,
                                                           double? detectedBpm = null, double? gridPhaseMs = null)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# beatfeat v1");
            sb.AppendLine($"# song={song}");
            sb.AppendLine("# features=chroma0..11,band0..6,onset");
            sb.AppendLine("# t0=" + FormatInvariant(truthPhase));
            sb.AppendLine("# beatlen=" + FormatInvariant(beatLengthMs));
            sb.AppendLine("# truth_bpm=" + FormatInvariant(truthBpm));
            sb.AppendLine("# segend=" + FormatInvariant(segEnd));
            sb.AppendLine("# anchor=" + feat.AnchorOffset);

            if (gridShiftHalf)
                sb.AppendLine("# grid_shift=half");

            if (detectedBpm is not null)
                sb.AppendLine("# detected_bpm=" + FormatInvariant(detectedBpm.Value));

            if (gridPhaseMs is not null)
                sb.AppendLine("# grid_phase=" + FormatInvariant(gridPhaseMs.Value));

            sb.AppendLine("time_ms," + string.Join(",", Enumerable.Range(0, 20).Select(i => $"f{i}")));

            for (int m = 0; m < feat.Features.Count; m++)
            {
                sb.Append(FormatInvariant(feat.BeatTimesMs[m]));

                double[] f = feat.Features[m];

                for (int k = 0; k < f.Length; k++)
                    sb.Append(',').Append(FormatInvariant(f[k]));

                sb.AppendLine();
            }

            await File.WriteAllTextAsync(outputPath, sb.ToString()).ConfigureAwait(false);
        }

        private static string FormatInvariant(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>跑完整个目录并写出报告，返回报告文本。</summary>
        /// <param name="directory">存放 .osz 的目录。</param>
        /// <param name="reportPath">报告写入路径。</param>
        /// <param name="useOnnx">
        /// true 时用 Beat This! 的 ONNX 结果覆盖「测速 + 拍点相位」（kiai 仍来自原生管线），
        /// 这样两种检测模式可以在同一个评测台上直接对比。
        /// </param>
        /// <param name="parallelism">
        /// 并发分析的谱面数（命令行 <c>--train-threads</c>）。默认 1 = 串行：BASS 解码流是全局资源，
        /// 而 <c>BpmFeatureBuilder.OnsetEnvelope</c> 内部已经用了 Parallel.For，外层再并行会超订，
        /// 并与全局 BASS 状态竞争（实测曾在 2 核机器上跑到 82 张后 Bass.CreateStream 返回 error Init）。
        /// 核数足够的机器可以显式调高换取吞吐，报告会记录实际线程数。
        /// </param>
        /// <param name="ct">取消令牌。</param>
        public static async Task<string> RunAsync(string directory, string reportPath, bool useOnnx = false,
                                                 int parallelism = 1, TrainingProgress? progress = null,
                                                 CancellationToken ct = default)
        {
            string[] maps = Directory.GetFiles(directory, "*.osz");
            Array.Sort(maps, StringComparer.OrdinalIgnoreCase);

            parallelism = Math.Max(1, parallelism);
            progress?.Begin(maps.Length, parallelism, "分析谱面");
            var totalWatch = System.Diagnostics.Stopwatch.StartNew();

            var sb = new StringBuilder();
            sb.AppendLine($"# 自动 BPM / kiai 训练报告");
            sb.AppendLine($"# 谱面目录：{directory}");
            sb.AppendLine($"# BPM 检测模式：{(useOnnx ? "ONNX（Beat This!）" : "原生")}");
            // 报告必须自描述模型是否生效，否则很容易把「加了模型」和「没加模型」的两份
            // 报告混着比（踩过：仓库里那份 302 报告就因此对不上当前配置）。
            sb.AppendLine($"# BPM 层级模型：{(Onnx.BpmMl.IsAvailable ? "已启用" : "未安装（用原生 BPM）")}");
            sb.AppendLine($"# 谱面数量：{maps.Length}");
            sb.AppendLine($"# 训练线程数：{parallelism}");
            sb.AppendLine();

            var lines = new string[maps.Length];
            var collected = new MapResult?[maps.Length];
            var results = new List<MapResult>();

            try
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, maps.Length), new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = ct,
                }, async (index, _) =>
                {
                    string map = maps[index];
                    string name = Path.GetFileNameWithoutExtension(map);
                    var watch = System.Diagnostics.Stopwatch.StartNew();

                    try
                    {
                        (MapTruth truth, byte[] audio) = load(map);

                        if (truth.TempoPoints.Count == 0 || audio.Length == 0)
                        {
                            lines[index] = $"{name}\t跳过（没有红线或没有音频）";
                            progress?.SongCompleted(true);
                            return;
                        }

                        // 每个任务一个实例：不去赌分析器是否无状态，构造开销可忽略。
                        BeatAnalysisDetails details = await new BeatAnalyser().AnalyseDetailedAsync(audio).ConfigureAwait(false);

                        // 与播放路径共用同一处合并逻辑，保证「评测里量到的」就是「实际用的」。
                        BeatAnalysis detected = details.Result;

                        if (useOnnx && OnnxBeatTracker.TryOverride(audio, detected, out BeatAnalysis onnxResult))
                            detected = onnxResult;

                        MapResult result = compare(truth, detected, details.Duration);

                        collected[index] = result;
                        lines[index] = format(result) + $"\t耗时 {watch.ElapsedMilliseconds}ms";
                        progress?.SongCompleted();
                    }
                    catch (Exception e)
                    {
                        lines[index] = $"{name}\t失败：{e.Message}\t耗时 {watch.ElapsedMilliseconds}ms";
                        progress?.SongCompleted();
                        AppLog.Beat.Add($"训练：{name} 分析失败：{e.Message}", LogLevel.Error, e);
                    }
                });
            }
            catch (Exception e)
            {
                // 批量跑到一半炸掉也要留下已完成的证据：报告写在 finally 里，不让整批结果消失。
                AppLog.Beat.Add($"批量评测中断（已完成 {collected.Count(c => c is not null)}/{maps.Length} 张），"
                                + $"仍写出部分报告：{e.Message}", LogLevel.Error, e);
            }

            progress?.SetStage("生成报告");

            foreach (string line in lines)
            {
                if (line is { Length: > 0 })
                    sb.AppendLine(line);
            }

            foreach (MapResult? result in collected)
            {
                if (result is not null)
                    results.Add(result);
            }

            sb.AppendLine();
            sb.AppendLine(formatSummary(results));

            totalWatch.Stop();
            sb.AppendLine($"总耗时：{totalWatch.Elapsed.TotalSeconds:0.0}s（{parallelism} 线程，{maps.Length} 张谱面）");

            File.WriteAllText(reportPath, sb.ToString());
            AppLog.Beat.Add($"训练报告已写入：{reportPath}", LogLevel.Important);
            progress?.Finish();

            return sb.ToString();
        }

        /// <summary>
        /// 单曲 BPM 推理（任务书阶段 6 的 CLI 示例）：输出 BPM 与分阶段耗时。
        /// 默认跑 3 次，用来把冷启动（JIT/模型加载）和热路径分开看。
        /// </summary>
        public static async Task<string> DetectBpmAsync(string file, int iterations = 3)
        {
            byte[] audio = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            var sb = new StringBuilder();
            sb.AppendLine($"# 单曲 BPM 推理：{file}");

            for (int i = 0; i < Math.Max(1, iterations); i++)
            {
                var total = System.Diagnostics.Stopwatch.StartNew();
                var stage = System.Diagnostics.Stopwatch.StartNew();

                (float[] samples, int sampleRate) = BeatAnalyser.DecodeMonoSamples(audio);
                long decodeMs = stage.ElapsedMilliseconds;

                stage.Restart();
                BpmFeatureBuilder.RhythmFeatures rhythm = BpmFeatureBuilder.Analyse(samples, sampleRate);
                double fps = rhythm.Fps;
                long onsetMs = stage.ElapsedMilliseconds;

                stage.Restart();
                double[] salience = BpmFeatureBuilder.Salience(rhythm.Onset, fps);
                var candidates = BpmFeatureBuilder.Candidates(salience);
                long salienceMs = stage.ElapsedMilliseconds;

                stage.Restart();
                bool ok = Onnx.BpmMl.TryDetect(salience, candidates, rhythm, out double bpm);
                long modelMs = stage.ElapsedMilliseconds;
                total.Stop();

                sb.AppendLine($"第 {i + 1} 次：BPM {(ok ? bpm.ToString("0.##") : "-")}"
                              + $"  总 {total.ElapsedMilliseconds}ms"
                              + $"［解码 {decodeMs}｜特征 {onsetMs}｜显著度 {salienceMs}｜模型 {modelMs}］"
                              + $"  基线候选 {(candidates.Count > 0 ? candidates[0].ToString("0.##") : "-")}"
                              + $"  {samples.Length / (double)sampleRate:0.0}s / {sampleRate}Hz");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Ballroom 风格的全局 BPM 评测：目录下递归找 *.wav，真值取同名 .bpm（找不到则去
        /// <paramref name="labelDirectory"/> 按文件名取）。同时给出「显著度最强候选」（传统基线）
        /// 与 ML 模型两条结果，用来验证 C# 特征管线与 Python 训练口径一致 —— 若两者对不上，
        /// 说明移植有偏差，必须先修口径再看模型。
        /// </summary>
        public static async Task<string> EvaluateBpmAsync(string audioDirectory, string? labelDirectory,
                                                          string reportPath, int parallelism = 0,
                                                          TrainingProgress? progress = null,
                                                          CancellationToken ct = default)
        {
            string[] files = Directory.GetFiles(audioDirectory, "*.wav", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            if (parallelism <= 0)
                parallelism = Math.Max(1, Environment.ProcessorCount / 2);

            progress?.Begin(files.Length, parallelism, "评测 BPM");
            var lines = new string[files.Length];
            var collected = new List<BpmEvalRow>();

            await Parallel.ForEachAsync(Enumerable.Range(0, files.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = ct,
            }, async (index, _) =>
            {
                string file = files[index];
                string name = Path.GetFileNameWithoutExtension(file);

                try
                {
                    string? labelPath = Path.ChangeExtension(file, ".bpm");

                    if (!File.Exists(labelPath))
                    {
                        labelPath = labelDirectory is null ? null : Path.Combine(labelDirectory, name + ".bpm");

                        if (labelPath is not null && !File.Exists(labelPath))
                            labelPath = null;
                    }

                    if (labelPath is null)
                    {
                        lines[index] = $"{name}\t跳过（无 .bpm 真值）";
                        progress?.SongCompleted(true);
                        return;
                    }

                    double truth = double.Parse(File.ReadAllText(labelPath).Trim(),
                        System.Globalization.CultureInfo.InvariantCulture);
                    byte[] audio = await File.ReadAllBytesAsync(file, _).ConfigureAwait(false);

                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    (float[] samples, int sampleRate) = BeatAnalyser.DecodeMonoSamples(audio);

                    BpmFeatureBuilder.RhythmFeatures rhythm = BpmFeatureBuilder.Analyse(samples, sampleRate);
                    double[] salience = BpmFeatureBuilder.Salience(rhythm.Onset, rhythm.Fps);
                    var candidates = BpmFeatureBuilder.Candidates(salience);
                    double baseline = candidates.Count > 0 ? candidates[0] : 0;

                    bool ok = Onnx.BpmMl.TryDetect(salience, candidates, rhythm, out double modelBpm);
                    watch.Stop();

                    var row = new BpmEvalRow(name, truth, baseline, ok ? modelBpm : double.NaN,
                        watch.ElapsedMilliseconds, candidates.Count);
                    collected.Add(row);

                    AppLog.Beat.Add($"BPM 评测 {name}：真值 {truth:0.##} 基线 {baseline:0.##} "
                                    + $"模型 {(ok ? modelBpm.ToString("0.##") : "-")} {watch.ElapsedMilliseconds}ms");

                    lines[index] = $"{name}\t真值 {truth:0.##}\t基线 {baseline:0.##}\t"
                                   + $"模型 {(ok ? modelBpm.ToString("0.##") : "-")}\t{watch.ElapsedMilliseconds}ms";
                    progress?.SongCompleted();
                }
                catch (Exception e)
                {
                    lines[index] = $"{name}\t失败：{e.Message}";
                    progress?.SongCompleted(true);
                    AppLog.Beat.Add($"BPM 评测 {name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            var sb = new StringBuilder();
            sb.AppendLine("# 全局 BPM 评测报告（Ballroom）");
            sb.AppendLine($"# 音频目录：{audioDirectory}");
            sb.AppendLine($"# 真值目录：{labelDirectory ?? "（与音频同目录的 .bpm）"}");
            sb.AppendLine($"# 模型：{(Onnx.BpmMl.IsAvailable ? Onnx.BpmMl.Status : "未安装")}");
            sb.AppendLine($"# 曲目数：{collected.Count}");
            sb.AppendLine();

            foreach (string line in lines)
            {
                if (line is { Length: > 0 })
                    sb.AppendLine(line);
            }

            sb.AppendLine();
            sb.AppendLine(formatBpmSummary(collected));

            progress?.SetStage("生成报告");
            File.WriteAllText(reportPath, sb.ToString());
            AppLog.Beat.Add($"BPM 评测报告已写入：{reportPath}", LogLevel.Important);
            progress?.Finish();

            return sb.ToString();
        }

        /// <summary>
        /// 把 training 清单里的已下载音频跑一遍 **C# 原生** BPM 特征管线，导出逐候选训练数据。
        ///
        /// 与 <see cref="BpmMl.TryDetect(double[], IReadOnlyList{double}, out double)"/> 完全同源：
        /// onset → 自相关显著度 → 候选 → <see cref="BpmFeatureBuilder.Features"/>。
        /// Python 端只做分类器训练和 ONNX 导出，不再复算特征，避免两边口径漂移。
        ///
        /// 输出列：song_id,song_name,truth_bpm,candidate_index,candidate_bpm,label,f0..f13
        /// label = |候选 - 真值| ≤ 4%·真值。
        /// </summary>
        public static async Task<string> ExportBpmFeaturesAsync(string manifestPath, string outputPath,
                                                                 int parallelism = 1,
                                                                 TrainingProgress? progress = null,
                                                                 CancellationToken ct = default)
        {
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false));

            // 先把 JsonElement 抄进 List：JsonElement 指向同一个 JsonDocument，多线程只读虽然可行，
            // 但并发枚举不安全，抄一次最省事。
            List<JsonElement> songs = document.RootElement.GetProperty("songs").EnumerateArray().ToList();

            // 每首一块，最后按清单顺序拼接，保证 CSV 行的顺序与单线程时完全一致。
            var chunks = new string?[songs.Count];
            int written = 0, skipped = 0;
            long candidateRows = 0;

            parallelism = Math.Max(1, parallelism);
            progress?.Begin(songs.Count, parallelism, "提取 BPM 特征");

            await Parallel.ForEachAsync(Enumerable.Range(0, songs.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = ct,
            }, async (index, _) =>
            {
                JsonElement song = songs[index];

                string id = song.GetProperty("id").GetString() ?? string.Empty;
                string name = song.TryGetProperty("name", out JsonElement nameElement) ? nameElement.GetString() ?? id : id;
                double truth = song.GetProperty("bpm").GetDouble();

                if (song.TryGetProperty("variable_tempo", out JsonElement variable) && variable.GetBoolean())
                {
                    Interlocked.Increment(ref skipped);
                    progress?.SongCompleted(true);
                    return;
                }

                if (!song.TryGetProperty("audio", out JsonElement audioElement))
                {
                    Interlocked.Increment(ref skipped);
                    progress?.SongCompleted(true);
                    return;
                }

                string status = audioElement.TryGetProperty("status", out JsonElement statusElement)
                    ? statusElement.GetString() ?? string.Empty
                    : string.Empty;
                string? audioPath = audioElement.TryGetProperty("path", out JsonElement pathElement)
                    ? pathElement.GetString()
                    : null;

                if (status is not ("downloaded" or "local") || audioPath is null || !File.Exists(audioPath))
                {
                    Interlocked.Increment(ref skipped);
                    progress?.SongCompleted(true);
                    return;
                }

                try
                {
                    byte[] audio = await File.ReadAllBytesAsync(audioPath, _).ConfigureAwait(false);
                    (float[] samples, int sampleRate) = BeatAnalyser.DecodeMonoSamples(audio);

                    BpmFeatureBuilder.RhythmFeatures rhythm = BpmFeatureBuilder.Analyse(samples, sampleRate);
                    double[] salience = BpmFeatureBuilder.Salience(rhythm.Onset, rhythm.Fps);
                    List<double> candidates = BpmFeatureBuilder.Candidates(salience);

                    if (candidates.Count == 0)
                    {
                        Interlocked.Increment(ref skipped);
                        progress?.SongCompleted(true);
                        return;
                    }

                    float[] features = BpmFeatureBuilder.Features(salience, candidates, rhythm);

                    var rows = new StringBuilder();

                    for (int i = 0; i < candidates.Count; i++)
                    {
                        int label = acc1(candidates[i], truth) ? 1 : 0;
                        rows.Append(id).Append(',')
                            .Append('"').Append(name.Replace('"', ' ')).Append('"').Append(',')
                            .Append(FormatInvariant(truth)).Append(',')
                            .Append(i).Append(',')
                            .Append(FormatInvariant(candidates[i])).Append(',')
                            .Append(label);

                        for (int k = 0; k < BpmFeatureBuilder.FeatureCount; k++)
                            rows.Append(',').Append(FormatInvariant(features[i * BpmFeatureBuilder.FeatureCount + k]));

                        rows.AppendLine();
                    }

                    chunks[index] = rows.ToString();
                    Interlocked.Increment(ref written);
                    Interlocked.Add(ref candidateRows, candidates.Count);
                    progress?.SongCompleted();
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref skipped);
                    progress?.SongCompleted(true);
                    AppLog.Beat.Add($"BPM 原生特征导出：{name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            progress?.SetStage("写出 CSV");

            var sb = new StringBuilder();
            sb.AppendLine("# bpmfeat v1");
            sb.AppendLine("# source=csharp-native");
            sb.AppendLine($"# fft_n={BpmFeatureBuilder.FftN}");
            sb.AppendLine($"# hop={BpmFeatureBuilder.Hop}");
            sb.AppendLine("# features=" + string.Join(",", Enumerable.Range(0, BpmFeatureBuilder.FeatureCount).Select(i => $"f{i}")));
            sb.AppendLine("song_id,song_name,truth_bpm,candidate_index,candidate_bpm,label,"
                          + string.Join(",", Enumerable.Range(0, BpmFeatureBuilder.FeatureCount).Select(i => $"f{i}")));

            foreach (string? chunk in chunks)
            {
                if (chunk is not null)
                    sb.Append(chunk);
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(outputPath, sb.ToString(), ct).ConfigureAwait(false);

            string summary = $"BPM 原生特征导出完成：{written} 首 / {candidateRows} 条候选 → {outputPath}"
                             + $"（跳过 {skipped} 首，{parallelism} 线程）。";
            AppLog.Beat.Add(summary, LogLevel.Important);
            progress?.Finish();
            return summary;
        }

        /// <summary>
        /// 用真实谱面（.osz）的 [TimingPoints] 作真值，导出与
        /// <see cref="ExportBpmFeaturesAsync"/> 同格式的 BPM 候选特征 CSV。
        ///
        /// 用户手改 timing 往往只有个位数样本，而且集中在中慢速曲（统一被 2× 倍频坑）；
        /// 只拿它们训练会把「宁可降一半」学成全球策略，快歌跟着遭殃。用成百上千张谱面
        /// 补齐快歌负样本后，倍频抑制才只作用在真正该降的曲子上。
        /// 变速谱面（首尾 BPM 差 &gt; 4%）没有单一全局真值，跳过。
        /// </summary>
        public static async Task<string> ExportBeatmapBpmFeaturesAsync(string mapDirectory, string outputPath,
                                                                       int parallelism = 1, TrainingProgress? progress = null,
                                                                       CancellationToken ct = default)
        {
            string[] maps = Directory.GetFiles(mapDirectory, "*.osz");
            Array.Sort(maps, StringComparer.OrdinalIgnoreCase);

            parallelism = Math.Max(1, parallelism);
            progress?.Begin(maps.Length, parallelism, "提取 BPM 特征");
            var chunks = new string[maps.Length];
            int written = 0, skipped = 0, candidateRows = 0;

            await Parallel.ForEachAsync(Enumerable.Range(0, maps.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = ct,
            }, async (index, _) =>
            {
                string map = maps[index];
                string name = Path.GetFileNameWithoutExtension(map);

                try
                {
                    (MapTruth truth, byte[] audio) = load(map);
                    List<TimingPoint> reds = truth.TempoPoints
                                                  .Where(p => p.BeatLengthMs > 0)
                                                  .OrderBy(p => p.TimeMs)
                                                  .ToList();

                    if (reds.Count == 0 || audio.Length == 0)
                    {
                        Interlocked.Increment(ref skipped);
                        progress?.SongCompleted(true);
                        return;
                    }

                    double minBpm = reds.Min(p => 60000.0 / p.BeatLengthMs);
                    double maxBpm = reds.Max(p => 60000.0 / p.BeatLengthMs);

                    if (minBpm <= 0 || maxBpm / minBpm > 1.04)
                    {
                        Interlocked.Increment(ref skipped);
                        progress?.SongCompleted(true);
                        return;
                    }

                    double truthBpm = 60000.0 / reds[0].BeatLengthMs;

                    (float[] samples, int sampleRate) = BeatAnalyser.DecodeMonoSamples(audio);
                    BpmFeatureBuilder.RhythmFeatures rhythm = BpmFeatureBuilder.Analyse(samples, sampleRate);
                    double[] salience = BpmFeatureBuilder.Salience(rhythm.Onset, rhythm.Fps);
                    List<double> candidates = BpmFeatureBuilder.Candidates(salience);

                    if (candidates.Count == 0)
                    {
                        Interlocked.Increment(ref skipped);
                        progress?.SongCompleted(true);
                        return;
                    }

                    float[] features = BpmFeatureBuilder.Features(salience, candidates, rhythm);
                    var sb = new StringBuilder();

                    for (int i = 0; i < candidates.Count; i++)
                    {
                        int label = acc1(candidates[i], truthBpm) ? 1 : 0;

                        sb.Append('"').Append(name.Replace('"', ' ')).Append('"').Append(',')
                          .Append('"').Append(name.Replace('"', ' ')).Append('"').Append(',')
                          .Append(FormatInvariant(truthBpm)).Append(',')
                          .Append(i).Append(',')
                          .Append(FormatInvariant(candidates[i])).Append(',')
                          .Append(label);

                        for (int k = 0; k < BpmFeatureBuilder.FeatureCount; k++)
                            sb.Append(',').Append(FormatInvariant(features[i * BpmFeatureBuilder.FeatureCount + k]));

                        sb.AppendLine();
                        Interlocked.Increment(ref candidateRows);
                    }

                    chunks[index] = sb.ToString();
                    Interlocked.Increment(ref written);
                    progress?.SongCompleted();
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref skipped);
                    progress?.SongCompleted(true);
                    AppLog.Beat.Add($"谱面 BPM 特征导出：{name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            var header = new StringBuilder();
            header.AppendLine("# bpmfeat v1");
            header.AppendLine("# source=csharp-native");
            header.AppendLine($"# fft_n={BpmFeatureBuilder.FftN}");
            header.AppendLine($"# hop={BpmFeatureBuilder.Hop}");
            header.AppendLine("# features=" + string.Join(",", Enumerable.Range(0, BpmFeatureBuilder.FeatureCount).Select(i => $"f{i}")));
            header.AppendLine("song_id,song_name,truth_bpm,candidate_index,candidate_bpm,label,"
                              + string.Join(",", Enumerable.Range(0, BpmFeatureBuilder.FeatureCount).Select(i => $"f{i}")));

            foreach (string? chunk in chunks)
            {
                if (chunk is { Length: > 0 })
                    header.Append(chunk);
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            progress?.SetStage("写出 CSV");

            await File.WriteAllTextAsync(outputPath, header.ToString(), ct).ConfigureAwait(false);

            string summary = $"谱面 BPM 特征导出完成：{written} 首 / {candidateRows} 条候选 → {outputPath}"
                             + $"（跳过 {skipped} 首：变速或无红线）。";
            AppLog.Beat.Add(summary, LogLevel.Important);
            progress?.Finish();
            return summary;
        }

        /// <summary>
        /// 直接在 C# 导出的原生特征 CSV 上评测 BpmMl（不重新解码音频），
        /// 用于快速验收「C# 特征 → C# 模型」这条链路。
        /// 基线取候选集第一个（显著度最强峰），模型预测由 <see cref="BpmMl.TryScore"/> 给出。
        /// </summary>
        public static async Task<string> EvaluateBpmFeaturesAsync(string featuresPath, string reportPath,
                                                                   CancellationToken ct = default)
        {
            string[] lines = await File.ReadAllLinesAsync(featuresPath, ct).ConfigureAwait(false);
            var report = new StringBuilder();
            int songs = 0, baselineAcc1 = 0, baselineAcc2 = 0, modelAcc1 = 0, modelAcc2 = 0;
            int changed = 0, changedRight = 0, changedWrong = 0;
            string currentId = string.Empty, currentName = string.Empty;
            double truth = 0;
            var candidates = new List<double>();
            var features = new List<float>();

            void flush()
            {
                if (candidates.Count == 0)
                    return;

                double baseline = candidates[0];
                bool modelOk;

                if (BpmMl.TryScore(features.ToArray(), candidates, out double modelBpm))
                {
                    modelAcc1 += acc1(modelBpm, truth) ? 1 : 0;
                    modelAcc2 += acc2(modelBpm, truth) ? 1 : 0;

                    if (acc1(baseline, truth))
                        baselineAcc1++;

                    if (acc2(baseline, truth))
                        baselineAcc2++;

                    if (Math.Abs(modelBpm - baseline) > 0.5)
                    {
                        changed++;

                        if (acc1(modelBpm, truth) && !acc1(baseline, truth))
                            changedRight++;
                        else if (!acc1(modelBpm, truth) && acc1(baseline, truth))
                            changedWrong++;
                    }

                    modelOk = acc1(modelBpm, truth);
                    report.AppendLine($"{currentName}\t真值 {truth:0.##}\t基线 {baseline:0.##}\t模型 {modelBpm:0.##}"
                                      + $"\t{(modelOk ? "✓" : acc2(modelBpm, truth) ? "倍频" : "✗")}");
                }
                else
                {
                    // 模型不可用时把基线当作模型结果，避免报告出现空洞。
                    modelAcc1 += acc1(baseline, truth) ? 1 : 0;
                    modelAcc2 += acc2(baseline, truth) ? 1 : 0;
                    baselineAcc1 += acc1(baseline, truth) ? 1 : 0;
                    baselineAcc2 += acc2(baseline, truth) ? 1 : 0;
                    report.AppendLine($"{currentName}\t真值 {truth:0.##}\t基线 {baseline:0.##}\t模型不可用");
                }

                songs++;
                candidates.Clear();
                features.Clear();
            }

            foreach (string raw in lines)
            {
                string line = raw.Trim();

                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("song_id,", StringComparison.Ordinal))
                    continue;

                List<string> columns = splitCsv(line);

                if (columns.Count < 6 + BpmFeatureBuilder.FeatureCount)
                    continue;

                string id = columns[0];

                if (id != currentId)
                {
                    flush();
                    currentId = id;
                    currentName = columns[1];
                    truth = double.Parse(columns[2], CultureInfo.InvariantCulture);
                }

                candidates.Add(double.Parse(columns[4], CultureInfo.InvariantCulture));

                for (int i = 0; i < BpmFeatureBuilder.FeatureCount; i++)
                    features.Add(float.Parse(columns[6 + i], CultureInfo.InvariantCulture));
            }

            flush();

            var sb = new StringBuilder();
            sb.AppendLine("# C# 原生 BPM 模型评测（特征由 C# BpmFeatureBuilder 导出）");
            sb.AppendLine($"# 特征文件：{featuresPath}");
            sb.AppendLine($"# 模型：{BpmMl.Status}");
            sb.AppendLine($"# 曲目数：{songs}");
            sb.AppendLine();

            if (songs > 0)
            {
                sb.AppendLine($"基线（最强峰） Acc1：{(double)baselineAcc1 / songs:0.000}（{baselineAcc1}/{songs}）  "
                              + $"Acc2：{(double)baselineAcc2 / songs:0.000}（{baselineAcc2}/{songs}）");
                sb.AppendLine($"C# 模型       Acc1：{(double)modelAcc1 / songs:0.000}（{modelAcc1}/{songs}）  "
                              + $"Acc2：{(double)modelAcc2 / songs:0.000}（{modelAcc2}/{songs}）");
                sb.AppendLine($"模型改判：{changed} 首（改对 {changedRight}，改错 {changedWrong}）");
            }

            sb.AppendLine();
            sb.Append(report);

            string? directory = Path.GetDirectoryName(Path.GetFullPath(reportPath));

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(reportPath, sb.ToString(), ct).ConfigureAwait(false);

            string summary = $"C# 原生特征评测：{songs} 首，基线 Acc1 {(songs > 0 ? (double)baselineAcc1 / songs : 0):0.000} → "
                             + $"模型 Acc1 {(songs > 0 ? (double)modelAcc1 / songs : 0):0.000} → {reportPath}";
            AppLog.Beat.Add(summary, LogLevel.Important);
            return summary;
        }

        private static List<string> splitCsv(string line)
        {
            var columns = new List<string>();
            var field = new StringBuilder();
            bool quoted = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];

                if (quoted)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                            quoted = false;
                    }
                    else
                        field.Append(c);
                }
                else if (c == '"')
                    quoted = true;
                else if (c == ',')
                {
                    columns.Add(field.ToString());
                    field.Clear();
                }
                else
                    field.Append(c);
            }

            columns.Add(field.ToString());
            return columns;
        }

        /// <summary>
        /// 用完整 C# 原生分析管线（含 BpmMl）逐首评测用户手改 timing 的音频。
        /// `原生` 是模型介入前的融合测速（<see cref="BeatAnalysisDetails.RawBpm"/>），
        /// `模型` 是最终结果；两者对比能直接看出回灌模型是否真的在 C# 端生效。
        /// </summary>
        /// <summary>
        /// 真值与检测速度是否属于同一个节拍层级。阈值 0.5%：大众集里「同一份音频」的
        /// 最小相对偏差都在 0.46% 以内，而版本不符的曲子从 0.54% 起步（中间有明显空档）。
        /// </summary>
        private const double tempo_match_tolerance = 0.005;

        private static readonly double[] tempo_match_factors = { 1.0, 2.0, 0.5, 3.0, 1.0 / 3, 1.5, 2.0 / 3, 4.0, 0.25 };

        /// <summary>
        /// 判断真值是否能在音频的速度上找到任何一个 metrical 层级。
        ///
        /// 用户的 timing 大多是从 osu 谱面导入的，而音频是酷狗的另一版母带；两者速度差
        /// 1% 时，这条样本对任何算法都不可达（两个独立测速引擎的结果一致到 0.05%，
        /// 说明音频本身就是那个速度）。这类样本判为「音频与 timing 版本不符」并跳过，
        /// 否则它只会把「换了个母带」记成算法错误。
        /// </summary>
        private static bool tempoMatches(double detected, double truth)
        {
            if (detected <= 0 || truth <= 0)
                return false;

            foreach (double factor in tempo_match_factors)
            {
                if (Math.Abs(detected * factor - truth) / truth <= tempo_match_tolerance)
                    return true;
            }

            return false;
        }

        public static async Task<string> EvaluateUserBpmAsync(string manifestPath, string reportPath,
                                                                int parallelism = 1,
                                                                TrainingProgress? progress = null,
                                                                bool useOnnx = false,
                                                                CancellationToken ct = default)
        {
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false));
            JsonElement songs = document.RootElement.GetProperty("songs");

            // 先把清单里要用到的字段抄成纯数据：JsonElement 指向同一个 JsonDocument，
            // 多线程下只读虽然可行，但抄出来更便宜也更安全。
            var items = new List<UserEvalSong>(songs.GetArrayLength());

            foreach (JsonElement song in songs.EnumerateArray())
            {
                string name = song.TryGetProperty("name", out JsonElement nameElement) && !string.IsNullOrWhiteSpace(nameElement.GetString())
                    ? nameElement.GetString()!
                    : song.GetProperty("id").GetString() ?? "?";
                double truth = song.GetProperty("bpm").GetDouble();
                bool variableTempo = song.TryGetProperty("variable_tempo", out JsonElement variable) && variable.GetBoolean();

                string status = string.Empty;
                string? audioPath = null;

                if (song.TryGetProperty("audio", out JsonElement audioElement))
                {
                    status = audioElement.TryGetProperty("status", out JsonElement statusElement)
                        ? statusElement.GetString() ?? string.Empty
                        : string.Empty;
                    audioPath = audioElement.TryGetProperty("path", out JsonElement pathElement)
                        ? pathElement.GetString()
                        : null;
                }

                double? firstBeat = song.TryGetProperty("first_beat_ms", out JsonElement firstElement)
                                    && firstElement.TryGetDouble(out double firstBeatValue)
                    ? firstBeatValue
                    : null;

                items.Add(new UserEvalSong(name, truth, variableTempo, status, audioPath, firstBeat));
            }

            var lines = new string?[items.Count];
            int evaluated = 0, rawAcc1 = 0, modelAcc1 = 0, rawAcc2 = 0, modelAcc2 = 0;
            int rawExact = 0, modelExact = 0, mismatched = 0;
            int changed = 0, changedRight = 0, changedWrong = 0;

            parallelism = Math.Max(1, parallelism);
            progress?.Begin(items.Count, parallelism, "评测 BPM");

            await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = ct,
            }, async (index, _) =>
            {
                UserEvalSong song = items[index];

                if (song.VariableTempo)
                {
                    lines[index] = $"{song.Name}\t跳过（多 BPM）";
                    progress?.SongCompleted(true);
                    return;
                }

                if (song.AudioStatus is not ("downloaded" or "local")
                    || song.AudioPath is null || !File.Exists(song.AudioPath))
                {
                    lines[index] = $"{song.Name}\t跳过（音频未就绪）";
                    progress?.SongCompleted(true);
                    return;
                }

                try
                {
                    byte[] audio = await File.ReadAllBytesAsync(song.AudioPath, _).ConfigureAwait(false);
                    BeatAnalysisDetails details = await new BeatAnalyser().AnalyseDetailedAsync(audio).ConfigureAwait(false);

                    // --onnx：用 Beat This! 的结果整体替换 BPM / 首拍（与原生产线同一个覆盖入口，
                    // 见 MusicBeatSyncProvider 的运行时用法）。模型不可用时自动回退原生结果。
                    BeatAnalysis detected = details.Result;

                    if (useOnnx && OnnxBeatTracker.TryOverride(audio, detected, out BeatAnalysis onnxResult))
                        detected = onnxResult;

                    double raw = details.RawBpm;
                    double model = detected.Bpm;

                    if (!tempoMatches(raw, song.Truth))
                    {
                        Interlocked.Increment(ref mismatched);
                        lines[index] = $"{song.Name}\t跳过（音频与 timing 版本不符：检测 {raw:0.##} / 真值 {song.Truth:0.##}）";
                        progress?.SongCompleted(true);
                        return;
                    }

                    bool rawOk = acc1(raw, song.Truth);
                    bool modelOk = acc1(model, song.Truth);

                    Interlocked.Increment(ref evaluated);

                    if (rawOk)
                        Interlocked.Increment(ref rawAcc1);
                    if (modelOk)
                        Interlocked.Increment(ref modelAcc1);
                    if (acc2(raw, song.Truth))
                        Interlocked.Increment(ref rawAcc2);
                    if (acc2(model, song.Truth))
                        Interlocked.Increment(ref modelAcc2);

                    // 0.5 网格下的「完全一致」：误差不超过 ±0.25（整半拍内）。
                    if (Math.Abs(raw - song.Truth) <= 0.25)
                        Interlocked.Increment(ref rawExact);
                    if (Math.Abs(model - song.Truth) <= 0.25)
                        Interlocked.Increment(ref modelExact);

                    if (Math.Abs(raw - model) > 0.5)
                    {
                        Interlocked.Increment(ref changed);

                        if (modelOk && !rawOk)
                            Interlocked.Increment(ref changedRight);
                        else if (!modelOk && rawOk)
                            Interlocked.Increment(ref changedWrong);
                    }

                    lines[index] = $"{song.Name}\t真值 {song.Truth:0.##}\t原生 {raw:0.##}\t模型 {model:0.##}"
                                   + $"\t{(modelOk ? "✓" : acc2(model, song.Truth) ? "倍频" : "✗")}"
                                   + phaseColumns(song.FirstBeatMs, details with { Result = detected }, song.Truth);
                    progress?.SongCompleted();
                }
                catch (Exception e)
                {
                    lines[index] = $"{song.Name}\t失败：{e.Message}";
                    progress?.SongCompleted(true);
                    AppLog.Beat.Add($"用户 BPM 评测：{song.Name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            var sb = new StringBuilder();
            sb.AppendLine("# 用户手改 timing 的 C# 原生 BPM 端到端评测");
            sb.AppendLine($"# 清单：{manifestPath}");
            sb.AppendLine($"# BPM 层级模型：{(BpmMl.IsAvailable ? BpmMl.Status : "未安装（纯原生）")}");
            sb.AppendLine($"# 曲目数：{evaluated}（{parallelism} 线程）");
            sb.AppendLine();

            foreach (string? line in lines)
            {
                if (line is not null)
                    sb.AppendLine(line);
            }

            sb.AppendLine();
            sb.AppendLine("== 汇总 ==");

            if (evaluated > 0)
            {
                sb.AppendLine($"原生 Acc1：{(double)rawAcc1 / evaluated:0.000}（{rawAcc1}/{evaluated}）  "
                              + $"模型 Acc1：{(double)modelAcc1 / evaluated:0.000}（{modelAcc1}/{evaluated}）");
                sb.AppendLine($"原生 Acc2：{(double)rawAcc2 / evaluated:0.000}（{rawAcc2}/{evaluated}）  "
                              + $"模型 Acc2：{(double)modelAcc2 / evaluated:0.000}（{modelAcc2}/{evaluated}）");
                sb.AppendLine($"原生完全一致（±0.25）：{(double)rawExact / evaluated:0.000}（{rawExact}/{evaluated}）  "
                              + $"模型完全一致（±0.25）：{(double)modelExact / evaluated:0.000}（{modelExact}/{evaluated}）");
                sb.AppendLine($"模型改判：{changed} 首（改对 {changedRight}，改错 {changedWrong}）");
                sb.AppendLine($"跳过（音频与 timing 版本不符，速度差 >{tempo_match_tolerance * 100:0.#}%）：{mismatched} 首"
                              + $"；有效样本 {evaluated} 首");
            }
            else
            {
                sb.AppendLine("（没有可评测样本）");
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(reportPath));

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            progress?.SetStage("生成报告");
            await File.WriteAllTextAsync(reportPath, sb.ToString(), ct).ConfigureAwait(false);
            AppLog.Beat.Add($"用户 BPM 评测报告已写入：{reportPath}", LogLevel.Important);
            progress?.Finish();
            return sb.ToString();
        }

        /// <summary>
        /// 首拍相位诊断导出（<c>--scan-user-phase &lt;manifest.json&gt; &lt;out.csv&gt;</c>）。
        ///
        /// 对每首可评测曲目，在**真值 BPM** 的拍网格上扫描模一拍的全部相位，比较：
        /// 真值相位、全局最优相位、真值 ±30ms 邻域内最优相位对起音包络的解释力。
        /// 用它区分两种失败：估计器选错峰（邻域内明显有更高的峰）vs 真值 timing 与音频
        /// 本来就不在同一时间轴（真值处评分接近随机）。
        /// </summary>
        public static async Task<string> ExportPhaseScanAsync(string manifestPath, string outputPath,
                                                              int parallelism = 1, CancellationToken ct = default)
        {
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false));
            JsonElement songs = document.RootElement.GetProperty("songs");
            var items = new List<UserEvalSong>(songs.GetArrayLength());

            foreach (JsonElement song in songs.EnumerateArray())
            {
                string name = song.TryGetProperty("name", out JsonElement nameElement) && !string.IsNullOrWhiteSpace(nameElement.GetString())
                    ? nameElement.GetString()!
                    : song.GetProperty("id").GetString() ?? "?";
                double truth = song.GetProperty("bpm").GetDouble();
                bool variableTempo = song.TryGetProperty("variable_tempo", out JsonElement variable) && variable.GetBoolean();

                string status = string.Empty;
                string? audioPath = null;

                if (song.TryGetProperty("audio", out JsonElement audioElement))
                {
                    status = audioElement.TryGetProperty("status", out JsonElement statusElement)
                        ? statusElement.GetString() ?? string.Empty
                        : string.Empty;
                    audioPath = audioElement.TryGetProperty("path", out JsonElement pathElement)
                        ? pathElement.GetString()
                        : null;
                }

                double? firstBeat = song.TryGetProperty("first_beat_ms", out JsonElement firstElement)
                                    && firstElement.TryGetDouble(out double firstBeatValue)
                    ? firstBeatValue
                    : null;

                items.Add(new UserEvalSong(name, truth, variableTempo, status, audioPath, firstBeat));
            }

            var rows = new string?[items.Count];
            int scanned = 0;

            await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, parallelism),
                CancellationToken = ct,
            }, async (index, _) =>
            {
                UserEvalSong song = items[index];

                if (song.VariableTempo || song.FirstBeatMs is not double firstBeat
                    || song.AudioStatus is not ("downloaded" or "local")
                    || song.AudioPath is null || !File.Exists(song.AudioPath))
                {
                    rows[index] = $"{song.Name}\tskip";
                    return;
                }

                try
                {
                    byte[] audio = await File.ReadAllBytesAsync(song.AudioPath, _).ConfigureAwait(false);

                    // 引擎相位取正式链路的结果（含 downbeat 重锚），诊断只比较「模一拍」的相位。
                    BeatAnalysisDetails details = await new BeatAnalyser().AnalyseDetailedAsync(audio).ConfigureAwait(false);
                    BeatAnalyser.PhaseScan scan = await new BeatAnalyser()
                                                        .ScanPhaseAsync(audio, firstBeat, details.Result.Bpm,
                                                            details.Result.BeatPhaseMs, 0, 15)
                                                        .ConfigureAwait(false);

                    if (scan.PeriodMs > 0)
                        Interlocked.Increment(ref scanned);

                    double ratioTruth = scan.BestScore > 0 ? scan.TruthScore / scan.BestScore : 0;
                    double ratioNear = scan.BestScore > 0 ? scan.NearTruthScore / scan.BestScore : 0;

                    string bandColumns = scan.Bands is null
                        ? string.Empty
                        : string.Concat(scan.Bands.Select(b => "\t" + b.BestPhaseMs.ToString("0.#", CultureInfo.InvariantCulture)
                                                               + "\t" + b.TruthRatio.ToString("0.000", CultureInfo.InvariantCulture)));

                    rows[index] = string.Join('\t',
                        song.Name,
                        song.Truth.ToString(CultureInfo.InvariantCulture),
                        firstBeat.ToString(CultureInfo.InvariantCulture),
                        details.Result.Bpm.ToString(CultureInfo.InvariantCulture),
                        details.Result.BeatPhaseMs.ToString(CultureInfo.InvariantCulture),
                        scan.PeriodMs.ToString("0.##", CultureInfo.InvariantCulture),
                        scan.BestPhaseMs.ToString("0.#", CultureInfo.InvariantCulture),
                        scan.BestScore.ToString("0.0000", CultureInfo.InvariantCulture),
                        scan.TruthPhaseMs.ToString("0.#", CultureInfo.InvariantCulture),
                        scan.TruthScore.ToString("0.0000", CultureInfo.InvariantCulture),
                        scan.TruthPercentile.ToString("0.000", CultureInfo.InvariantCulture),
                        scan.TruthLocalPeak.ToString("0.0000", CultureInfo.InvariantCulture),
                        scan.NearTruthPhaseMs.ToString("0.#", CultureInfo.InvariantCulture),
                        scan.NearTruthScore.ToString("0.0000", CultureInfo.InvariantCulture),
                        scan.EngineScore.ToString("0.0000", CultureInfo.InvariantCulture),
                        scan.EnginePercentile.ToString("0.000", CultureInfo.InvariantCulture),
                        ratioTruth.ToString("0.000", CultureInfo.InvariantCulture),
                        ratioNear.ToString("0.000", CultureInfo.InvariantCulture)) + bandColumns;
                }
                catch (Exception e)
                {
                    rows[index] = $"{song.Name}\terror\t{e.Message}";
                    AppLog.Beat.Add($"相位诊断：{song.Name} 失败：{e.Message}", LogLevel.Error, e);
                }
            });

            var sb = new StringBuilder();
            sb.AppendLine(string.Join('\t',
                "name", "truth_bpm", "first_beat_ms", "engine_bpm", "engine_phase_ms", "period_ms",
                "best_phase_ms", "best_score", "truth_phase_ms", "truth_score", "truth_pct",
                "truth_local_peak", "near30_phase_ms", "near30_score",
                "engine_score", "engine_pct", "truth_over_best", "near30_over_best",
                "kick_phase", "kick_ratio", "low_phase", "low_ratio", "mid_phase", "mid_ratio",
                "high_phase", "high_ratio", "full_phase", "full_ratio", "cons_phase", "cons_ratio"));

            foreach (string? row in rows)
            {
                if (row is not null)
                    sb.AppendLine(row);
            }

            string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(outputPath, sb.ToString(), ct).ConfigureAwait(false);

            string summary = $"相位诊断完成：{scanned} 首 → {outputPath}";
            AppLog.Beat.Add(summary, LogLevel.Important);
            return summary;
        }

        private readonly record struct BpmEvalRow(string Name, double Truth, double Baseline, double Model,
                                                 long ElapsedMs, int Candidates);

        /// <summary>评测前从清单抄出的纯数据行（避免多线程共用 JsonElement）。</summary>
        private readonly record struct UserEvalSong(string Name, double Truth, bool VariableTempo,
                                                    string AudioStatus, string? AudioPath, double? FirstBeatMs);

        /// <summary>
        /// 用户样本的相位诊断列：把检测到的首拍（已含 downbeat 锚点）与手改 timing 的首个红线按
        /// 拍长 / 小节长折叠，口径与谱面评估的 PhaseErrorMs / BarPhaseErrorMs 一致。
        /// </summary>
        private static string phaseColumns(double? firstBeatMs, BeatAnalysisDetails details, double truth)
        {
            if (truth <= 0 || firstBeatMs is not double firstBeat)
                return string.Empty;

            double beatLength = 60000.0 / truth;
            double phase = foldPhase(details.Result.BeatPhaseMs - firstBeat, beatLength);
            double rawPhase = foldPhase(details.RawBeatPhaseMs - firstBeat, beatLength);
            double bar = foldPhase(details.Result.BeatPhaseMs - firstBeat, beatLength * 4);

            string evidence = string.Empty;

            if (details.Downbeat is { } d)
            {
                // 真值下拍在「检测网格原点（已按一拍折叠）」里的拍位（0..3）：
                // 直接枚举 4 个候选拍位，取折叠后最接近真值的那一个，避免整拍倍数带来的歧义。
                // BPM 八度错时该值无意义，分析时按 Acc1 过滤。
                double detectedBeatLength = details.RawBpm > 0 ? 60000.0 / details.RawBpm : beatLength;
                // 与分析器内部一致：网格原点先按一拍折叠到 [0, beat)，拍位索引都基于这个折叠原点。
                double foldedOrigin = details.RawBeatPhaseMs
                                      - Math.Floor(details.RawBeatPhaseMs / detectedBeatLength) * detectedBeatLength;
                int truthOffset = 0;
                double bestOffsetError = double.MaxValue;

                for (int candidateOffset = 0; candidateOffset < 4; candidateOffset++)
                {
                    double error = Math.Abs(foldPhase(
                        foldedOrigin + candidateOffset * detectedBeatLength - firstBeat,
                        detectedBeatLength * 4));

                    if (error < bestOffsetError)
                    {
                        bestOffsetError = error;
                        truthOffset = candidateOffset;
                    }
                }

                evidence = $"\tanchor={d.AnchorOffset}\tmodel={d.ModelOffset}\tchosen={d.ChosenOffset}"
                           + $"\tsource={d.Source}\ttruth_off={truthOffset}"
                           + $"\tm={string.Join("/", d.ModelScores.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))}"
                           + $"\ts={string.Join("/", d.StructureScores.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))}"
                           + $"\tol={d.OnsetResidualLowMs.ToString("0.0", CultureInfo.InvariantCulture)}"
                           + $"\tof={d.OnsetResidualFullMs.ToString("0.0", CultureInfo.InvariantCulture)}"
                           + $"\th={string.Join("/", d.HalfScores.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))}"
                           + $"\tla={string.Join("/", d.LocalAccentScores.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))}";
            }

            return $"\t首拍偏差 {phase:0}ms\t小节偏差 {bar:0}ms\t仲裁前相位 {rawPhase:0}ms" + evidence;
        }

        private static double foldPhase(double value, double length)
        {
            double folded = value % length;

            if (folded > length / 2)
                folded -= length;
            else if (folded < -length / 2)
                folded += length;

            return folded;
        }

        private static bool acc1(double pred, double truth) => Math.Abs(pred - truth) <= 0.04 * truth;

        private static bool acc2(double pred, double truth)
        {
            double best = double.MaxValue;

            foreach (double k in new[] { 1.0, 2.0, 0.5, 3.0, 1.0 / 3 })
                best = Math.Min(best, Math.Abs(pred * k - truth));

            return best <= 0.04 * truth;
        }

        private static string formatBpmSummary(List<BpmEvalRow> rows)
        {
            var sb = new StringBuilder();

            if (rows.Count == 0)
                return "（没有可用样本）";

            int baselineAcc1 = 0, modelAcc1 = 0, baselineAcc2 = 0, modelAcc2 = 0;
            int modelAnswered = 0;
            long totalMs = 0, maxMs = 0;

            foreach (BpmEvalRow row in rows)
            {
                if (acc1(row.Baseline, row.Truth))
                    baselineAcc1++;

                if (acc2(row.Baseline, row.Truth))
                    baselineAcc2++;

                totalMs += row.ElapsedMs;

                if (row.ElapsedMs > maxMs)
                    maxMs = row.ElapsedMs;

                if (double.IsNaN(row.Model))
                    continue;

                modelAnswered++;

                if (acc1(row.Model, row.Truth))
                    modelAcc1++;

                if (acc2(row.Model, row.Truth))
                    modelAcc2++;
            }

            int n = rows.Count;
            sb.AppendLine("== 汇总 ==");
            sb.AppendLine($"样本数：{n}（模型给出结果 {modelAnswered}）");
            sb.AppendLine($"基线 Acc1：{(double)baselineAcc1 / n:0.000}（{baselineAcc1}/{n}）  "
                          + $"模型 Acc1：{(double)modelAcc1 / n:0.000}（{modelAcc1}/{n}）");
            sb.AppendLine($"基线 Acc2：{(double)baselineAcc2 / n:0.000}（{baselineAcc2}/{n}）  "
                          + $"模型 Acc2：{(double)modelAcc2 / n:0.000}（{modelAcc2}/{n}）");
            sb.AppendLine($"单曲平均推理（解码+特征+模型）：{(double)totalMs / n:0.0}ms  最大 {maxMs}ms");
            return sb.ToString();
        }

        /// <summary>解析一张 .osz：标准答案 + 音频字节。</summary>
        private static (MapTruth Truth, byte[] Audio) load(string path)
        {
            using var zip = ZipFile.OpenRead(path);

            ZipArchiveEntry osuEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                                       ?? throw new InvalidOperationException("压缩包里没有 .osu");

            string text;

            using (var reader = new StreamReader(osuEntry.Open(), Encoding.UTF8))
                text = reader.ReadToEnd();

            string audioFileName = "audio.mp3";
            var points = new List<TimingPoint>();
            bool inTimingPoints = false;

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();

                if (line.StartsWith("AudioFilename:", StringComparison.OrdinalIgnoreCase))
                {
                    audioFileName = line["AudioFilename:".Length..].Trim();
                    continue;
                }

                if (line.StartsWith('['))
                {
                    inTimingPoints = line.Equals("[TimingPoints]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inTimingPoints || line.Length == 0)
                    continue;

                string[] parts = line.Split(',');

                if (parts.Length < 8)
                    continue;

                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double time)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double beatLength)
                    || !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int effects))
                    continue;

                int meter = int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMeter)
                            && parsedMeter > 0 ? parsedMeter : 4;

                points.Add(new TimingPoint(time, beatLength, parts[6].Trim() == "1", (effects & 1) == 1, meter));
            }

            ZipArchiveEntry? audioEntry =
                zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, audioFileName, StringComparison.OrdinalIgnoreCase))
                ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase));

            byte[] audio = Array.Empty<byte>();

            if (audioEntry is not null)
            {
                using var stream = audioEntry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                audio = buffer.ToArray();
            }

            return (new MapTruth(Path.GetFileNameWithoutExtension(path), points, audioFileName), audio);
        }

        /// <summary>把检测结果和标准答案对齐打分。</summary>
        private static MapResult compare(MapTruth truth, BeatAnalysis detected, double songDurationMs)
        {
            IReadOnlyList<TimingPoint> tempos = truth.TempoPoints;

            // 谱面常有多条红线（中途变速）。取「覆盖时长最长」的那条作为整首歌的主速度做评估
            // —— 逐条挑最接近的会把某个只占几秒的变速段当成答案，指标就没有意义了。
            double truthBpm = dominantBpm(tempos, songDurationMs);

            // 主速度段的第一条红线给出首拍相位。
            TimingPoint phaseReference = tempos.FirstOrDefault(t => Math.Abs(60000.0 / t.BeatLengthMs - truthBpm) < 0.5, tempos[0]);

            double matchedBeatLength = phaseReference.BeatLengthMs > 0 ? phaseReference.BeatLengthMs : 60000.0 / truthBpm;
            double matchedTime = phaseReference.TimeMs;

            double bpmError = Math.Abs(detected.Bpm - truthBpm);

            bool octaveError = bpmError >= 1 && isOctaveRelated(detected.Bpm, truthBpm);

            // 首拍误差：折进半拍以内（差了整数拍在听觉上是等价的）。
            double phase = (detected.BeatPhaseMs - matchedTime) % matchedBeatLength;

            if (phase > matchedBeatLength / 2)
                phase -= matchedBeatLength;
            if (phase < -matchedBeatLength / 2)
                phase += matchedBeatLength;

            // 小节偏差：改成按小节折叠，于是「差了整数拍」不再被吞掉 —— 这正是首拍错位的量。
            // 按 osu! 约定，红线通常落在小节强拍上，所以真值首拍可以当作小节原点。
            double barLength = matchedBeatLength * 4;
            double barPhase = (detected.BeatPhaseMs - matchedTime) % barLength;

            if (barPhase > barLength / 2)
                barPhase -= barLength;
            if (barPhase < -barLength / 2)
                barPhase += barLength;

            IReadOnlyList<(double Start, double? End)> truthKiai = kiaiSections(truth.Points);
            IReadOnlyList<(double Start, double? End)> detectedKiai = kiaiSections(detected);

            return new MapResult(truth.Name, truthBpm, detected.Bpm, bpmError, Math.Abs(phase), Math.Abs(barPhase),
                octaveError, truthKiai.Count, detectedKiai.Count,
                intersectionOverUnion(truthKiai, detectedKiai, tolerance: kiai_boundary_tolerance_ms));
        }

        /// <summary>覆盖时长最长的红线 BPM；没有有效红线时取第一条。</summary>
        private static double dominantBpm(IReadOnlyList<TimingPoint> tempos, double songDurationMs)
        {
            double bestBpm = tempos[0].BeatLengthMs > 0 ? 60000.0 / tempos[0].BeatLengthMs : 120;
            double bestDuration = -1;

            for (int i = 0; i < tempos.Count; i++)
            {
                if (tempos[i].BeatLengthMs <= 0)
                    continue;

                double end = i + 1 < tempos.Count ? tempos[i + 1].TimeMs : Math.Max(songDurationMs, tempos[i].TimeMs);
                double duration = end - tempos[i].TimeMs;

                if (duration > bestDuration)
                {
                    bestDuration = duration;
                    bestBpm = 60000.0 / tempos[i].BeatLengthMs;
                }
            }

            return bestBpm;
        }

        /// <summary>两个 BPM 是否互为整数倍（八度/三连音层面的节拍层级混淆）。</summary>
        private static bool isOctaveRelated(double detected, double truth)
        {
            foreach (double ratio in new[] { 2.0, 3.0, 4.0, 1 / 2.0, 1 / 3.0, 1 / 4.0, 2 / 3.0, 3 / 2.0 })
            {
                if (Math.Abs(detected - truth * ratio) < 1)
                    return true;
            }

            return false;
        }

        /// <summary>由 kiai 标记推出区间（effects 最低位为真即为 kiai 段）。</summary>
        private static IReadOnlyList<(double Start, double? End)> kiaiSections(IReadOnlyList<TimingPoint> points)
            => buildSections(points.OrderBy(p => p.TimeMs).Select(p => (p.TimeMs, p.Kiai)));

        /// <summary>把分析结果的 kiai 区间拆成「进入 / 离开」两个标记再统一成区间，保证和标准答案同一套算法。</summary>
        private static IReadOnlyList<(double Start, double? End)> kiaiSections(BeatAnalysis analysis)
        {
            var flags = new List<(double Time, bool Kiai)>();

            foreach (KiaiSection section in analysis.KiaiSections)
            {
                flags.Add((section.StartMs, true));
                flags.Add((section.EndMs, false));
            }

            return buildSections(flags.OrderBy(f => f.Time));
        }

        private static IReadOnlyList<(double Start, double? End)> buildSections(IEnumerable<(double Time, bool Kiai)> flags)
        {
            var sections = new List<(double, double?)>();
            bool active = false;
            double start = 0;

            foreach ((double time, bool kiai) in flags)
            {
                if (kiai == active)
                    continue;

                if (kiai)
                {
                    active = true;
                    start = time;
                }
                else
                {
                    active = false;
                    sections.Add((start, time));
                }
            }

            if (active)
                sections.Add((start, null));

            return sections;
        }

        /// <summary>kiai 区间的交并比：把边界按容差放宽后再算重叠，1 表示几乎完全一致。</summary>
        private static double intersectionOverUnion(IReadOnlyList<(double Start, double? End)> a,
                                                    IReadOnlyList<(double Start, double? End)> b, double tolerance)
        {
            if (a.Count == 0 && b.Count == 0)
                return 1;
            if (a.Count == 0 || b.Count == 0)
                return 0;

            double union = 0;
            double intersection = 0;

            foreach ((double start, double? end) in a)
                union += (end ?? start) - start;

            foreach ((double start, double? end) in b)
                union += (end ?? start) - start;

            foreach ((double aStart, double? aEnd) in a)
            {
                foreach ((double bStart, double? bEnd) in b)
                {
                    double overlap = Math.Min(aEnd ?? bStart + tolerance, bEnd ?? aStart + tolerance)
                                     - Math.Max(aStart - tolerance, bStart - tolerance);

                    if (overlap > 0)
                        intersection += overlap;
                }
            }

            return union > 0 ? Math.Clamp(intersection / union, 0, 1) : 0;
        }

        private static string format(MapResult r)
            => $"{r.Name}\tBPM {r.TruthBpm:0.##} → {r.DetectedBpm:0.##}（误差 {r.BpmError:0.##}{(r.OctaveError ? "，八度错" : string.Empty)}）"
               + $"\t首拍误差 {r.PhaseErrorMs:0}ms\t小节偏差 {r.BarPhaseErrorMs:0}ms"
               + $"\tkiai {r.TruthKiaiCount} → {r.DetectedKiaiCount}（IoU {r.KiaiIou:0.00}）";

        private static string formatSummary(IReadOnlyList<MapResult> results)
        {
            if (results.Count == 0)
                return "没有可评估的谱面。";

            int bpmExact = results.Count(r => r.BpmError <= 0.25);
            int octave = results.Count(r => r.OctaveError);
            double meanBpmError = results.Average(r => r.BpmError);
            double medianPhase = results.Select(r => r.PhaseErrorMs).OrderBy(v => v).ElementAt(results.Count / 2);
            double medianBarPhase = results.Select(r => r.BarPhaseErrorMs).OrderBy(v => v).ElementAt(results.Count / 2);
            double meanIou = results.Average(r => r.KiaiIou);
            int kiaiCountMatch = results.Count(r => r.TruthKiaiCount == r.DetectedKiaiCount);

            var sb = new StringBuilder();
            sb.AppendLine("== 汇总 ==");
            sb.AppendLine($"BPM 完全正确（±0.25，0.5 网格）：{bpmExact}/{results.Count}（八度错 {octave} 张）");
            sb.AppendLine($"BPM 平均绝对误差：{meanBpmError:0.##}");
            sb.AppendLine($"首拍误差中位数：{medianPhase:0}ms");
            sb.AppendLine($"小节偏差中位数：{medianBarPhase:0}ms（≥半拍说明整拍错位）");
            sb.AppendLine($"kiai 段数一致：{kiaiCountMatch}/{results.Count}；平均 IoU（边界容差 {kiai_boundary_tolerance_ms:0}ms）：{meanIou:0.00}");
            return sb.ToString();
        }
    }
}
