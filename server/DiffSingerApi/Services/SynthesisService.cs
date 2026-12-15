using System.Collections.Concurrent;
using System.Text;
using DiffSingerApi.Models;
using NAudio.Wave;
using OpenUtau.Api;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtauRenderers = OpenUtau.Core.Render.Renderers;
using Serilog;

namespace DiffSingerApi.Services;

public partial class SynthesisService : IHostedService {
    private readonly ConcurrentDictionary<string, SynthesisJob> _jobs = new();
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly string _outputDir;
    private readonly string _uploadsDir;
    private readonly string _voicebanksDir;
    private readonly string _pcNsfHifiganSeedDir;
    private Thread? _workerThread;
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _signal = new(false);
    private bool _initialized;
    // 独立进程由外层队列控制渲染时机，重放历史编辑期间不启动后台循环。
    private bool _externallyScheduled = false;

    // Limits how many phrases can be running through the DiffSinger pipeline at the
    // same time. Multiple jobs interleave naturally on this semaphore, giving each
    // active user roughly fair access to local compute.
    private readonly SemaphoreSlim _renderConcurrency;
    // Limits how many jobs can be "in flight" (PrepareJob + RenderPhrases + merge)
    // at once. Prevents unbounded memory/phonemizer queue growth when many users
    // submit together. Jobs beyond this cap wait at the semaphore then proceed.
    private readonly SemaphoreSlim _jobConcurrency;

    /// <summary>
    /// 心跳 idle 超时秒数。客户端超过这个时间没发心跳就自动取消 job。
    /// 0 或负数表示禁用（本地调试时方便）。
    /// </summary>
    private readonly int _jobIdleTimeoutSeconds;

    public SynthesisService(IConfiguration config) {
        var basePath = AppContext.BaseDirectory;
        var configuredVoicebanksPath = config.GetValue<string>("VoicebanksPath");
        var configuredOutputPath = config.GetValue<string>("OutputPath");
        var configuredUploadsPath = config.GetValue<string>("UploadsPath");
        var configuredSeedPath = config.GetValue<string>("PcNsfHifiganSeedPath");
        _outputDir = ResolveRuntimePath(basePath, configuredOutputPath, "output");
        _uploadsDir = ResolveRuntimePath(basePath, configuredUploadsPath, "uploads");
        _voicebanksDir = ResolveRuntimePath(basePath, configuredVoicebanksPath, "voicebanks");
        // pc-nsf-hifigan 随项目打包的种子目录。服务端启动时若发现用户机器上
        // 的 OpenUtau Dependencies/pc-nsf-hifigan 缺失，会从该目录自动复制过去。
        _pcNsfHifiganSeedDir = ResolveRuntimePath(basePath, configuredSeedPath, Path.Combine("runtime-deps", "pc-nsf-hifigan"));
        Directory.CreateDirectory(_outputDir);
        Directory.CreateDirectory(_uploadsDir);
        Directory.CreateDirectory(_voicebanksDir);

        int defaultRenderSlots = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        int renderSlots = config.GetValue<int?>("MaxConcurrentPhraseRenders") ?? defaultRenderSlots;
        renderSlots = Math.Max(1, renderSlots);
        _renderConcurrency = new SemaphoreSlim(renderSlots, renderSlots);

        int defaultJobSlots = Math.Max(renderSlots * 2, 4);
        int jobSlots = config.GetValue<int?>("MaxConcurrentJobs") ?? defaultJobSlots;
        jobSlots = Math.Max(1, jobSlots);
        _jobConcurrency = new SemaphoreSlim(jobSlots, jobSlots);

        _jobIdleTimeoutSeconds = config.GetValue<int?>("JobIdleTimeoutSeconds") ?? 20;

        Log.Information(
            "SynthesisService concurrency: MaxConcurrentJobs={Jobs}, MaxConcurrentPhraseRenders={Renders}, JobIdleTimeoutSeconds={Idle}",
            jobSlots, renderSlots, _jobIdleTimeoutSeconds);
    }

    public string VoicebanksDir => _voicebanksDir;
    public bool IsInitialized => _initialized;

    public Task StartAsync(CancellationToken cancellationToken) {
        _workerThread = new Thread(WorkerLoop) {
            Name = "SynthesisWorker",
            IsBackground = true
        };
        _workerThread.Start();
        return Task.CompletedTask;
    }

    private readonly HashSet<Task> _activeTasks = new();

    private Task Track(Task task) {
        lock (_activeTasks) _activeTasks.Add(task);
        _ = task.ContinueWith(done => {
            lock (_activeTasks) _activeTasks.Remove(done);
            if (done.IsFaulted) Log.Error(done.Exception, "后台任务异常");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        _cts.Cancel();
        _signal.Set();
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        grace.CancelAfter(TimeSpan.FromSeconds(30));
        try {
            if (_workerThread is { } worker)
                await Task.Run(() => worker.Join()).WaitAsync(grace.Token);
            while (true) {
                Task[] tasks;
                lock (_activeTasks) tasks = _activeTasks.ToArray();
                if (tasks.Length == 0) break;
                try {
                    await Task.WhenAll(tasks).WaitAsync(grace.Token);
                } catch (Exception) when (!grace.IsCancellationRequested) {
                    // Track 已记录异常，继续等待其余任务。
                }
            }
        } catch (OperationCanceledException) {
            Log.Warning("等待合成任务退出的宽限期已结束");
        }
    }

    public string EnqueueJob(string midiPath, string singerId, string? defaultLanguageCode, List<NoteParamsEdit>? initialNoteParams = null) {
        // 不再自动取消其它 job —— 多用户并发下每个 job 独立运行。
        // 前端若需要放弃旧任务，应显式调用 DELETE /api/jobs/{id}。

        var job = new SynthesisJob {
            JobId = Guid.NewGuid().ToString("N")[..12],
            MidiPath = midiPath,
            SingerId = singerId,
            DefaultLanguageCode = DiffSingerPhonemizerSelector.NormalizeLanguageCode(defaultLanguageCode),
            Status = "queued",
            InitialNoteParams = initialNoteParams ?? new List<NoteParamsEdit>(),
        };
        _jobs[job.JobId] = job;
        _queue.Enqueue(job.JobId);
        _signal.Set();
        return job.JobId;
    }

    public SynthesisJob? GetJob(string jobId) {
        _jobs.TryGetValue(jobId, out var job);
        return job;
    }

    public PhonemeTimingSnapshotResponse GetPhonemeTimings(SynthesisJob job) {
        lock (job.RenderLock) {
            return PhonemeTimingAdapter.ReadSnapshot(job);
        }
    }

    /// <summary>
    /// 客户端心跳：更新 LastHeartbeatAt 告诉服务端"我还在"。
    /// 找不到 job 返回 false（前端据此停止后续心跳）。
    /// 已进入终态（completed/partial_failed/failed）的 job 也不再响应心跳 —— 它没必要"保活"，
    /// 后续清理由 CleanupOldJobs（1 小时 TTL）接管。
    /// </summary>
    public bool Heartbeat(string jobId) {
        if (!_jobs.TryGetValue(jobId, out var job)) return false;
        lock (job.RenderLock) {
            if (IsTerminal(job) || job.JobCts.IsCancellationRequested) return false;
            job.LastHeartbeatAt = DateTime.UtcNow;
            return true;
        }
    }

    private static bool IsTerminal(SynthesisJob job) =>
        job.Status is "completed" or "partial_failed" or "failed";

    public bool DeleteJob(string jobId) {
        if (!_jobs.TryRemove(jobId, out var job)) return false;
        job.JobCts.Cancel();
        Track(Task.Run(() => CleanupAfterRenderAsync(job)));
        return true;
    }

    private async Task CleanupAfterRenderAsync(SynthesisJob job) {
        await job.EditLock.WaitAsync();
        try {
            Task? render;
            lock (job.RenderLock) render = job.ActiveRenderTask;
            if (render != null) {
                try {
                    await render.WaitAsync(TimeSpan.FromSeconds(30));
                } catch (TimeoutException) {
                    // 推理可能无法立即中断，延迟清理，避免文件在删除后被重新写入。
                    Log.Warning("任务 {JobId} 退出超时，清理推迟至渲染结束", job.JobId);
                    await render;
                }
            }
            CleanupJobOutputArtifacts(job.JobId, includeMergedOutput: true);
            TryDeleteFile(job.MidiPath, "清理上传的 MIDI", job.JobId);
        } finally {
            job.EditLock.Release();
        }
    }

    public string SaveUploadedMidi(Stream stream, string fileName) {
        var safeName = $"{Guid.NewGuid():N}_{Path.GetFileName(fileName)}";
        var path = Path.Combine(_uploadsDir, safeName);
        using var fs = File.Create(path);
        stream.CopyTo(fs);
        return path;
    }

    private void WorkerLoop() {
        try {
            InitializeOpenUtau();
            _initialized = true;
            Log.Information("SynthesisService worker initialized.");
        } catch (Exception ex) {
            Log.Error(ex, "Failed to initialize OpenUtau engine.");
            return;
        }

        // Dispatcher loop: dequeue jobs and dispatch each to the thread pool so that
        // multiple jobs can run in parallel. Concurrency is bounded by _jobConcurrency
        // and individual phrase renders are bounded by _renderConcurrency.
        while (!_cts.IsCancellationRequested) {
            // 带超时 —— 没有新 job 也定期 tick 一下，执行 idle / 过期清理。
            // 5s 和 idle 阈值（20s）匹配：idle 触达后最多再拖 5s 就 kill。
            _signal.Wait(5_000);
            _signal.Reset();

            while (_queue.TryDequeue(out var jobId)) {
                if (_cts.IsCancellationRequested) break;
                if (!_jobs.TryGetValue(jobId, out var job)) continue;
                lock (job.RenderLock) StartRenderLoop(job, prepare: true);
            }

            CleanupOldJobs();
            CancelIdleJobs();
        }
    }

    // 调用者持有 RenderLock，注册任务和发布状态必须同时完成。
    private void StartRenderLoop(SynthesisJob job, bool prepare) {
        lock (_activeTasks) {
            if (_cts.IsCancellationRequested || job.JobCts.IsCancellationRequested) return;
            var source = CancellationTokenSource.CreateLinkedTokenSource(job.JobCts.Token, _cts.Token);
            job.RenderLoopCts = source;
            job.ActiveRenderTask = Track(Task.Run(() => ProcessJob(job, prepare, source)));
        }
    }

    private void ProcessJob(SynthesisJob job, bool prepare, CancellationTokenSource source) {
        var token = source.Token;
        bool acquired = false;
        try {
            if (prepare) {
                _jobConcurrency.Wait(token);
                acquired = true;
                job.Status = "preparing";
                job.Progress = "Loading MIDI...";
                PrepareJob(job);
                token.ThrowIfCancellationRequested();
                lock (job.RenderLock) {
                    job.RenderedSet.Clear();
                    job.Status = "rendering";
                }
            }
            RenderPhrases(job, job.AllPhrases!, job.Renderer!, token);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            Finish(job, "failed", "任务已取消");
        } catch (Exception ex) {
            Log.Error(ex, "任务 {JobId} 合成失败", job.JobId);
            Finish(job, "failed", ex.Message);
        } finally {
            if (acquired) _jobConcurrency.Release();
            lock (job.RenderLock) {
                if (job.RenderLoopCts == source) {
                    job.RenderLoopCts = null;
                    job.CurrentPhraseQuietGate.Set();
                }
            }
            source.Dispose();
        }
    }

    private static void Finish(SynthesisJob job, string status, string? error, string? output = null) {
        lock (job.RenderLock) {
            job.OutputPath = output;
            job.Error = error;
            job.Progress = null;
            job.CompletedAt = DateTime.UtcNow;
            job.Status = status;
        }
    }

    internal void CompleteRender(SynthesisJob job) {
        var phrases = job.Phrases;
        var completed = phrases?.Count(p => p.Status == "completed") ?? 0;
        if (completed == 0) {
            Finish(job, "failed", phrases?.FirstOrDefault(p => p.Error != null)?.Error ?? "没有成功渲染的短语");
            return;
        }
        if (completed != phrases!.Count || completed != (job.AllPhrases?.Count ?? phrases.Count)) {
            Finish(job, "partial_failed", $"仅成功渲染 {completed} 个短语，无法生成完整音频");
            return;
        }
        job.Progress = "正在合并音频...";
        var path = Path.Combine(_outputDir, $"{job.JobId}.wav");
        try {
            MergePhrasesToWav(job, path, job.SampleRate);
            Finish(job, "completed", null, path);
        } catch (Exception ex) {
            Log.Warning(ex, "任务 {JobId} 合并失败", job.JobId);
            Finish(job, "partial_failed", ex.Message);
        }
    }

    private void InitializeOpenUtau() {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        Preferences.Default.AdditionalSingerPath = _voicebanksDir;

        Directory.CreateDirectory(PathManager.Inst.CachePath);
        Directory.CreateDirectory(PathManager.Inst.SingersPath);

        // Classic UTAU 音源走 WORLDLINE-R 渲染路径，会调用 pc-nsf-hifigan vocoder
        // 去合成波形。保证该依赖在用户机器上到位，否则 Classic 渲染会抛异常。
        EnsurePcNsfHifiganDependency();

        // Classic UTAU 渲染链路通过 ToolsManager 解析 resampler / wavtool。
        // OpenUtau GUI 的 App 层会在启动时 Initialize() 这个单例，
        // 但我们只依赖 Core，必须手动初始化；否则 resamplersMap 是空的，
        // GetResampler 的 fallback 会抛 "The given key 'worldline' was not
        // present in the dictionary."。DiffSinger 路径不走这里，多初始化一次无害。
        try {
            ToolsManager.Inst.Initialize();
            Log.Information("ToolsManager initialized: {ResamplerCount} resampler(s), {WavtoolCount} wavtool(s).",
                ToolsManager.Inst.Resamplers.Count, ToolsManager.Inst.Wavtools.Count);
        } catch (Exception ex) {
            Log.Warning(ex, "ToolsManager.Initialize failed; Classic UTAU rendering may be unavailable.");
        }

        DocManager.Inst.Initialize(Thread.CurrentThread, TaskScheduler.Default);
        DocManager.Inst.PostOnUIThread = action => {
            DocManager.Inst.mainThread = Thread.CurrentThread;
            action();
        };

        SingerManager.Inst.Initialize();
        Log.Information("Found {Count} singer(s).", SingerManager.Inst.Singers.Count);
        foreach (var kv in SingerManager.Inst.Singers) {
            Log.Information("  {Key} ({Type})", kv.Key, kv.Value.SingerType);
        }
    }

    public void ReloadSingers() {
        Preferences.Default.AdditionalSingerPath = _voicebanksDir;
        SingerManager.Inst.Initialize();
    }

    /// <summary>
    /// 确保 pc-nsf-hifigan vocoder 可用。查找顺序：
    ///   1) OpenUtau Dependencies/pc-nsf-hifigan（已安装则什么都不做）
    ///   2) 配置/默认 seed 目录（随项目打包，推荐的主来源）
    ///   3) 项目自带 DiffSinger 声库里的 dsvocoder（最后兜底，能让 Classic 至少跑起来）
    /// </summary>
    private void EnsurePcNsfHifiganDependency() {
        const string pkgId = "pc-nsf-hifigan";
        var depPath = Path.Combine(PathManager.Inst.DependencyPath, pkgId);
        if (IsValidVocoderDir(depPath)) {
            Log.Information("pc-nsf-hifigan already installed at {Path}", depPath);
            return;
        }

        var seedDir = FindPcNsfHifiganSeed();
        if (seedDir == null) {
            Log.Warning("pc-nsf-hifigan vocoder not found in any seed location. "
                + "Classic UTAU voicebanks will fail to render. "
                + "Drop vocoder.yaml + model.onnx into {SeedDir}.", _pcNsfHifiganSeedDir);
            return;
        }

        try {
            Directory.CreateDirectory(PathManager.Inst.DependencyPath);
            CopyDirectory(seedDir, depPath);
            Log.Information("pc-nsf-hifigan seeded from {Seed} -> {Dep}", seedDir, depPath);
        } catch (Exception ex) {
            Log.Warning(ex, "Failed to seed pc-nsf-hifigan from {Seed} to {Dep}. "
                + "Classic UTAU rendering may fail.", seedDir, depPath);
        }
    }

    /// <summary>
    /// 校验一个目录是不是有效的 pc_nsf vocoder：vocoder.yaml 存在，且其中声明的 model 文件也在。
    /// </summary>
    private static bool IsValidVocoderDir(string dir) {
        if (!Directory.Exists(dir)) return false;
        var yamlPath = Path.Combine(dir, "vocoder.yaml");
        if (!File.Exists(yamlPath)) return false;
        try {
            var config = Yaml.DefaultDeserializer.Deserialize<OpenUtau.Core.DiffSinger.DsVocoderConfig>(
                File.ReadAllText(yamlPath, Encoding.UTF8));
            var modelPath = OpenUtau.Core.DiffSinger.DiffSingerUtils.ResolvePathWithinRoot(dir, config.model, dir);
            return File.Exists(modelPath);
        } catch {
            return false;
        }
    }

    /// <summary>
    /// 按优先级搜索种子：配置/默认 seed 目录 -> 声库内的 dsvocoder。
    /// </summary>
    internal string? FindPcNsfHifiganSeed() {
        if (IsValidVocoderDir(_pcNsfHifiganSeedDir)) {
            return _pcNsfHifiganSeedDir;
        }

        // 声库内置的 dsvocoder 兜底：yousa 等 DiffSinger 声库自带 pc_nsf 兼容 vocoder，
        // Classic 音源可以借用（音色不完全匹配但能跑）。只取第一个有效的。
        if (!Directory.Exists(_voicebanksDir)) return null;
        var options = new EnumerationOptions {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint
        };
        var pending = new Stack<string>();
        pending.Push(_voicebanksDir);
        while (pending.TryPop(out var parent)) {
            foreach (var dir in Directory.EnumerateDirectories(parent, "*", options)) {
                var name = Path.GetFileName(dir);
                if (VoicebankService.IsIgnoredEntry(name)) continue;
                if (name.Equals("dsvocoder", StringComparison.OrdinalIgnoreCase) && IsValidVocoderDir(dir)) {
                    Log.Warning("未找到 pc-nsf-hifigan，使用声库内置声码器 {Path}，音质可能有所不同。", dir);
                    return dir;
                }
                pending.Push(dir);
            }
        }

        return null;
    }

    private static void CopyDirectory(string source, string destination) {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source)) {
            var target = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, target, overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(source)) {
            var target = Path.Combine(destination, Path.GetFileName(dir));
            CopyDirectory(dir, target);
        }
    }

    /// <summary>
    /// 导出当前 PITD UCurve 数据为前端可用的稀疏控制点格式。
    /// xs 是全局 tick，ys 是 cent 偏移值。
    /// </summary>
    public (List<int> xs, List<int> ys) GetPitchDeviation(SynthesisJob job) {
        var allXs = new List<int>();
        var allYs = new List<int>();
        if (job.VoiceParts == null) return (allXs, allYs);

        foreach (var part in job.VoiceParts) {
            var pitchCurve = part.curves.FirstOrDefault(c => c.abbr == Ustx.PITD);
            if (pitchCurve == null || pitchCurve.IsEmpty) continue;
            for (int i = 0; i < pitchCurve.xs.Count; i++) {
                // UCurve 中 xs 是 part-local tick，转为全局 tick
                allXs.Add(pitchCurve.xs[i] + part.position);
                allYs.Add(pitchCurve.ys[i]);
            }
        }

        // 按 tick 排序
        if (allXs.Count > 1) {
            var zipped = allXs.Zip(allYs, (x, y) => (x, y)).OrderBy(p => p.x).ToList();
            allXs = zipped.Select(p => p.x).ToList();
            allYs = zipped.Select(p => p.y).ToList();
        }

        return (allXs, allYs);
    }

    /// <summary>
    /// 设置优先渲染的短语 index（从播放头位置开始）
    /// </summary>
    public void SetPriority(string jobId, int phraseIndex) {
        if (_jobs.TryGetValue(jobId, out var job)) {
            job.PriorityPhraseIndex = phraseIndex;
        }
    }

    /// <summary>
    /// 阶段 1: 准备 —— 加载 MIDI、音素化、音高预测、提取短语列表
    /// 此阶段完成后前端弹窗关闭，用户可以自由操作
    /// </summary>
    private (List<RenderPhrase> allPhrases, IRenderer renderer) PrepareJob(SynthesisJob job, CancellationToken token = default) {
        // Find singer
        var singer = SingerManager.Inst.Singers.Values
            .FirstOrDefault(s => s.Id == job.SingerId)
            ?? SingerManager.Inst.Singers.Values
                .FirstOrDefault(s => s.Id.Contains(job.SingerId));
        if (singer == null)
            throw new InvalidOperationException($"Singer not found: {job.SingerId}");

        // Load MIDI
        job.Progress = "Loading MIDI...";
        var project = MidiWriter.LoadProject(job.MidiPath);

        // 读取原始 MIDI PPQ（OpenUtau 内部统一用 480，需要记录原始值用于坐标换算）
        try {
            var midiFile = Melanchall.DryWetMidi.Core.MidiFile.Read(job.MidiPath, MidiWriter.BaseReadingSettings());
            if (midiFile.TimeDivision is Melanchall.DryWetMidi.Core.TicksPerQuarterNoteTimeDivision tpqn) {
                job.MidiPPQ = tpqn.TicksPerQuarterNote;
            }
        } catch { /* 读取失败则保持默认 480 */ }
        Log.Information("Job {JobId}: MIDI PPQ = {PPQ}, OpenUtau resolution = 480", job.JobId, job.MidiPPQ);

        // Find phonemizer（按音源类型区分：DiffSinger 用专属 phonemizer，Classic UTAU 用 Classic 兼容的）
        var phonemizerFactory = DiffSingerPhonemizerSelector.SelectForSinger(singer.SingerType, job.DefaultLanguageCode);
        // 按音源类型挑 renderer：
        //   - DiffSinger -> DIFFSINGER（内嵌 ONNX）
        //   - Classic UTAU -> CLASSIC（Worldline.Resample + SharpWavtool 拼接，纯原生 + C#）
        // 故意不走 WORLDLINE-R(2)：那条路径依赖 InitAnalysisConfig / WorldAnalysis 等
        // worldline v2 新入口；本仓库里打包的 libworldline 来自 0.1.565，早于新入口的
        // 加入时间，调用时会抛 "Unable to find an entry point named 'InitAnalysisConfig'"。
        var rendererName = singer.SingerType == USingerType.Classic
            ? OpenUtauRenderers.CLASSIC
            : OpenUtauRenderers.GetDefaultRenderer(singer.SingerType);
        Log.Information("Job {JobId}: singer type {Type}, phonemizer {Phonemizer}, renderer {Renderer}, language {Language}",
            job.JobId,
            singer.SingerType,
            phonemizerFactory?.type.FullName ?? "N/A",
            rendererName,
            job.DefaultLanguageCode);

        // Assign singer + phonemizer + renderer
        foreach (var track in project.tracks) {
            track.Singer = singer;
            if (phonemizerFactory != null)
                track.Phonemizer = phonemizerFactory.Create();
            track.RendererSettings.renderer = rendererName;
        }

        var voiceParts = project.parts.OfType<UVoicePart>().ToList();
        if (job.InitialNoteParams.Count > 0) {
            var initialNoteParams = ConvertNoteParamsToInternalPpq(job.InitialNoteParams, job.MidiPPQ);
            ApplyNoteParamsToNotes(job, voiceParts, initialNoteParams, clearPitchDeviation: false);
        }

        // NOTE: Do NOT call LoadProjectNotification here. DocManager.Inst.Project
        // is a global singleton and mutating it from concurrent PrepareJob calls
        // would race. After the PhonemizerRunner fix (project/track carried in the
        // request), nothing in our code path reads DocManager.Inst.Project anyway.

        // Phonemization
        job.Progress = "Phonemizing...";
        project.ValidateFull();

        Log.Information("Job {JobId}: waiting for phonemization, {Parts} voice part(s)...", job.JobId, voiceParts.Count);
        WaitForPhonemization(voiceParts, 120, 1000, "prepare", token);
        Log.Information("Job {JobId}: phonemization complete.", job.JobId);

        // Classic UTAU 不走音高预测路径；如果这里不更新 Progress，前端进度条会一直
        // 卡在 "Phonemizing..." 对应的 20%（直到渲染循环开始才跳到 90%+）。给一个
        // 中间状态让前端能正常推进；同时 DiffSinger 路径下面会立刻被 "Predicting
        // pitch..." 覆盖，不影响它的显示。
        job.Progress = "Building phrases...";

        project.Validate(new ValidateOptions { SkipPhonemizer = true });

        var totalPhrases = voiceParts.Sum(p => p.renderPhrases.Count);
        if (totalPhrases == 0) {
            if (token.WaitHandle.WaitOne(3000)) token.ThrowIfCancellationRequested();
            project.Validate(new ValidateOptions { SkipPhonemizer = true });
            totalPhrases = voiceParts.Sum(p => p.renderPhrases.Count);
        }
        if (totalPhrases == 0) {
            // 收集音素信息帮助排查：phonemizer 产出的 phoneme 数 vs 全部标 Error 的数。
            int totalPhonemes = 0;
            int erroredPhonemes = 0;
            var sampleErrored = new List<string>();
            foreach (var part in voiceParts) {
                foreach (var ph in part.phonemes) {
                    totalPhonemes++;
                    if (ph.Error) {
                        erroredPhonemes++;
                        if (sampleErrored.Count < 8 && !string.IsNullOrEmpty(ph.phoneme)) {
                            sampleErrored.Add(ph.phoneme);
                        }
                    }
                }
            }
            string hint;
            if (totalPhonemes == 0) {
                hint = "Phonemizer produced 0 phonemes. " +
                       "Check that the lyric language matches the chosen phonemizer/voicebank.";
            } else if (erroredPhonemes == totalPhonemes) {
                hint = $"All {totalPhonemes} phonemes failed oto lookup. " +
                       $"Sample failed phonemes: [{string.Join(", ", sampleErrored)}]. " +
                       "The voicebank may not contain matching aliases for these phonemes.";
            } else {
                hint = $"Phonemizer produced {totalPhonemes} phonemes but none survived to render phrases.";
            }
            Log.Error("Job {JobId}: no render phrases. {Hint}", job.JobId, hint);
            throw new InvalidOperationException("No render phrases generated. " + hint);
        }
        Log.Information("Job {JobId}: {Total} render phrase(s) built.", job.JobId, totalPhrases);

        // Auto-pitch（Classic UTAU 的 renderer.SupportsRenderPitch=false，会跳过这块）
        var renderer = project.tracks[0].RendererSettings.Renderer;
        if (renderer != null && renderer.SupportsRenderPitch) {
            job.Progress = "Predicting pitch...";
            ApplyAutoPitch(job, project, voiceParts, renderer, token);
        } else {
            Log.Information("Job {JobId}: renderer {Renderer} does not support pitch prediction, skipping.",
                job.JobId, renderer?.GetType().Name ?? "null");
        }

        // 提取短语列表
        var allPhrases = CollectAllPhrases(voiceParts);

        job.Phrases = allPhrases.Select((p, i) => new PhraseJob {
            Index = i,
            StartMs = p.positionMs - p.leadingMs,
            DurationMs = p.durationMs + p.leadingMs,
        }).ToList();

        // 提取音高曲线数据（从 phrase.pitches，每 5 tick 一个点）
        ExtractPitchCurve(job, voiceParts);

        // 保留渲染上下文供后续音高编辑使用
        job.Project = project;
        job.VoiceParts = voiceParts;
        job.AllPhrases = allPhrases;
        job.Renderer = renderer;

        Log.Information("Job {JobId}: preparation done, {Count} phrases extracted.", job.JobId, allPhrases.Count);

        return (allPhrases, renderer!);
    }

    private static void EnterInteractivePreparationPhase(SynthesisJob job, string progress) {
        job.Status = "preparing";
        job.Progress = progress;
    }

    private static void RestoreInteractivePhaseState(SynthesisJob job, string previousStatus, string? previousProgress) {
        job.Status = previousStatus;
        job.Progress = previousProgress;
    }

    internal void TransitionToBackgroundRenderPhase(SynthesisJob job, int affectedCount, int totalPhrases) {
        lock (job.RenderLock) {
            job.LastHeartbeatAt = DateTime.UtcNow;
            job.Revision++;
            job.CompletedAt = null;
            job.OutputPath = null;
            job.Error = null;
            job.Status = "rendering";
            job.Progress = $"正在渲染短语（0/{(affectedCount > 0 ? affectedCount : totalPhrases)}）";
            // 已暂停的循环仍绑定任务和服务令牌，开门后继续处理本次修改。
            if (!_externallyScheduled && job.RenderLoopCts == null) StartRenderLoop(job, prepare: false);
        }
    }

    private static bool PauseRenderLoopAndAwaitQuietPhrase(SynthesisJob job, int timeoutMs) {
        lock (job.RenderLock) {
            job.RenderGate.Reset();
            job.CurrentPhraseCts?.Cancel();
        }
        return job.CurrentPhraseQuietGate.Wait(timeoutMs);
    }

    private sealed class EditScope(SynthesisJob job) : IDisposable {
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() {
            job.RenderGate.Set();
            job.EditLock.Release();
            Finished.TrySetResult();
        }
    }

    internal IDisposable BeginEdit(SynthesisJob job, int timeoutMs = 15000) {
        job.EditLock.Wait();
        var scope = new EditScope(job);
        Track(scope.Finished.Task);
        try {
            if (job.Status is "queued" or "preparing" || !PauseRenderLoopAndAwaitQuietPhrase(job, timeoutMs))
                throw new EditNotesRejectedException("当前任务正在渲染中，请稍后重试");
            if (_cts.IsCancellationRequested || job.JobCts.IsCancellationRequested)
                throw new EditNotesRejectedException("任务已取消");
            return scope;
        } catch {
            scope.Dispose();
            throw;
        }
    }

    private string GetPhraseOutputPath(string jobId, int phraseIndex) {
        return Path.Combine(_outputDir, $"{jobId}_p{phraseIndex}.wav");
    }

    private static HashSet<string> CollectReferencedPhraseOutputPaths(SynthesisJob job) {
        var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (job.Phrases == null) {
            return keepPaths;
        }
        foreach (var phrase in job.Phrases) {
            if (string.IsNullOrWhiteSpace(phrase.OutputPath)) {
                continue;
            }
            keepPaths.Add(Path.GetFullPath(phrase.OutputPath));
        }
        return keepPaths;
    }

    private void CleanupJobOutputArtifacts(string jobId, IEnumerable<string>? keepPaths = null, bool includeMergedOutput = false) {
        if (!Directory.Exists(_outputDir)) {
            return;
        }

        var keepSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keepPaths != null) {
            foreach (var keepPath in keepPaths) {
                if (string.IsNullOrWhiteSpace(keepPath)) {
                    continue;
                }
                keepSet.Add(Path.GetFullPath(keepPath));
            }
        }

        foreach (var phrasePath in Directory.EnumerateFiles(_outputDir, $"{jobId}_p*.wav")) {
            var fullPath = Path.GetFullPath(phrasePath);
            if (keepSet.Contains(fullPath)) {
                continue;
            }
            TryDeleteFile(fullPath, "phrase output cleanup", jobId);
        }

        if (includeMergedOutput) {
            var mergedPath = Path.GetFullPath(Path.Combine(_outputDir, $"{jobId}.wav"));
            if (!keepSet.Contains(mergedPath)) {
                TryDeleteFile(mergedPath, "merged output cleanup", jobId);
            }
        }
    }

    private static void TryDeleteFile(string? path, string reason, string jobId) {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) {
            return;
        }
        try {
            File.Delete(path);
        } catch (Exception ex) {
            Log.Warning(ex, "Job {JobId}: failed during {Reason} for {Path}", jobId, reason, path);
        }
    }

    /// <summary>
    /// 阶段 2: 逐短语渲染，支持优先级调度
    /// 渲染顺序：优先渲染 PriorityPhraseIndex 开始的连续短语，然后回头补未渲染的
    /// edit-notes 会通过清除 RenderedSet 中的 index 来让本循环重新渲染受影响的短语
    /// </summary>
    internal void RenderPhrases(SynthesisJob job, List<RenderPhrase> allPhrases, IRenderer renderer, CancellationToken jobToken = default, Action<int>? phraseFinished = null) {
        try {
            RenderPhraseLoop(job, allPhrases, renderer, jobToken, phraseFinished);
        } finally {
            lock (job.RenderLock) {
                job.CurrentPhraseCts = null;
                job.CurrentPhraseQuietGate.Set();
            }
        }
    }

    private void RenderPhraseLoop(SynthesisJob job, List<RenderPhrase> allPhrases, IRenderer renderer,
        CancellationToken jobToken, Action<int>? phraseFinished) {
        while (true) {
            job.RenderGate.Wait(jobToken);
            int nextIndex;
            int total;
            List<RenderPhrase> currentPhrases;
            using var phraseCts = CancellationTokenSource.CreateLinkedTokenSource(jobToken);
            lock (job.RenderLock) {
                // 等待开门和取得锁之间可能发生编辑，必须重新检查。
                if (!job.RenderGate.IsSet) continue;
                jobToken.ThrowIfCancellationRequested();
                job.CurrentPhraseQuietGate.Reset();
                currentPhrases = job.AllPhrases ?? allPhrases;
                total = currentPhrases.Count;
                nextIndex = PickNextPhrase(job, total, job.RenderedSet);
                if (nextIndex >= 0) {
                    job.CurrentPhraseCts = phraseCts;
                    job.RenderedSet.Add(nextIndex);
                    job.Phrases![nextIndex].Status = "rendering";
                    job.Phrases[nextIndex].Error = null;
                    job.Progress = $"Rendering phrase {job.RenderedSet.Count}/{total}...";
                }
            }
            if (nextIndex < 0) {
                CompleteRender(job);
                return;
            }

            try {
                var phrase = currentPhrases[nextIndex];
                var progress = new Progress(total);
                RenderResult result;
                // Throttle concurrent phrase renders across all active jobs. Multiple
                // jobs waiting at this semaphore interleave fairly, sharing local
                // compute instead of one job monopolising it.
                bool renderSlotAcquired = false;
                try {
                    try {
                        _renderConcurrency.Wait(phraseCts.Token);
                        renderSlotAcquired = true;
                    } catch (OperationCanceledException) {
                        throw new OperationCanceledException("Phrase render cancelled before slot acquired.", phraseCts.Token);
                    }
                    var task = renderer.Render(phrase, progress, 0, phraseCts, true);
                    result = task.GetAwaiter().GetResult();
                } finally {
                    if (renderSlotAcquired) {
                        try { _renderConcurrency.Release(); } catch { /* ignore */ }
                    }
                }

                if (phraseCts.IsCancellationRequested) {
                    throw new OperationCanceledException("Phrase render cancelled by edit.", phraseCts.Token);
                }
                if (result?.samples == null) {
                    throw new InvalidOperationException("Renderer returned no samples.");
                }

                var phrasePath = Path.Combine(_outputDir, $"{job.JobId}_p{nextIndex}.wav");
                WriteSamplesToWav(phrasePath, result.samples, 44100);

                lock (job.RenderLock) {
                    if (!job.RenderedSet.Contains(nextIndex)) {
                        Log.Information("Job {JobId}: phrase {Index} was invalidated during render, discarding.", job.JobId, nextIndex);
                        continue;
                    }
                    if (nextIndex < job.Phrases!.Count) {
                        job.Phrases[nextIndex].OutputPath = phrasePath;
                        job.Phrases[nextIndex].Status = "completed";
                    }
                }

                Log.Information("Job {JobId}: phrase {Index}/{Total} completed.",
                    job.JobId, nextIndex, total);
            } catch (Exception) when (phraseCts.IsCancellationRequested) {
                // 被 edit 中断——把这个 phrase 从 RenderedSet 移除，让下一轮循环重新选择
                lock (job.RenderLock) {
                    job.RenderedSet.Remove(nextIndex);
                    if (nextIndex < job.Phrases!.Count)
                        job.Phrases[nextIndex].Status = "pending";
                }
                Log.Information("Job {JobId}: phrase {Index} interrupted by edit, will re-pick with priority.", job.JobId, nextIndex);
                // 不 break，继续循环——下一轮 PickNextPhrase 会按新优先级选择
            } catch (Exception ex) {
                // 用 Error 级别输出第一次失败的完整堆栈，后续同 job 内的失败回落到
                // Warning，避免日志噪声；但 Error 级别能让用户在终端里立刻看到。
                bool isFirstFailure;
                lock (job.RenderLock) {
                    isFirstFailure = job.Phrases == null
                        || !job.Phrases.Any(p => p.Status == "failed");
                }
                if (isFirstFailure) {
                    Log.Error(ex, "Job {JobId}: phrase {Index} failed (first failure).",
                        job.JobId, nextIndex);
                } else {
                    Log.Warning("Job {JobId}: phrase {Index} failed: {Error}",
                        job.JobId, nextIndex, ex.Message);
                }
                lock (job.RenderLock) {
                    if (nextIndex < job.Phrases!.Count) {
                        job.Phrases[nextIndex].Status = "failed";
                        job.Phrases[nextIndex].Error = ex.Message;
                    }
                }
            } finally {
                lock (job.RenderLock) {
                    job.CurrentPhraseCts = null;
                    job.CurrentPhraseQuietGate.Set();
                }
            }
            jobToken.ThrowIfCancellationRequested();
            phraseFinished?.Invoke(nextIndex);
        }
    }

    /// <summary>
    /// 选择下一个要渲染的短语 index
    /// 逻辑：如果有优先级请求，从该 index 开始往后找第一个未渲染的；
    ///       否则从头开始找第一个未渲染的
    /// </summary>
    private static int PickNextPhrase(SynthesisJob job, int total, HashSet<int> rendered) {
        int priority = job.PriorityPhraseIndex;

        // 如果有优先级请求，从 priority 开始往后找
        if (priority >= 0 && priority < total) {
            for (int i = priority; i < total; i++) {
                if (!rendered.Contains(i)) return i;
            }
        }

        // 从头开始找第一个未渲染的
        for (int i = 0; i < total; i++) {
            if (!rendered.Contains(i)) return i;
        }

        return -1; // 全部已渲染
    }

    /// <summary>
    /// 将 float[] 采样数据写为 16-bit mono WAV 文件
    /// </summary>
    private static void WriteSamplesToWav(string path, float[] samples, int sampleRate) {
        var format = new WaveFormat(sampleRate, 16, 1); // 16-bit mono
        using var writer = new WaveFileWriter(path, format);
        // 将 float 转为 16-bit PCM
        foreach (var sample in samples) {
            var clamped = Math.Clamp(sample, -1f, 1f);
            writer.WriteSample(clamped);
        }
    }

    /// <summary>
    /// 将所有已完成的短语按时间位置混合为完整 WAV
    /// </summary>
    private void MergePhrasesToWav(SynthesisJob job, string outputPath, int sampleRate) {
        if (job.Phrases == null || job.Phrases.Count == 0) throw new InvalidDataException("没有可合并的短语");

        // 计算总长度
        double maxEndMs = 0;
        foreach (var p in job.Phrases) {
            var end = p.StartMs + p.DurationMs;
            if (end > maxEndMs) maxEndMs = end;
        }
        // 额外加 1 秒余量
        int totalSamples = (int)((maxEndMs / 1000.0 + 1.0) * sampleRate);
        var mixBuffer = new float[totalSamples];

        // 逐短语读取并混合
        foreach (var phraseJob in job.Phrases) {
            if (phraseJob.Status != "completed" || !File.Exists(phraseJob.OutputPath))
                throw new InvalidDataException($"缺少短语 {phraseJob.Index} 的音频");

            using var reader = new WaveFileReader(phraseJob.OutputPath);
            var provider = reader.ToSampleProvider();
            int offsetSample = (int)(phraseJob.StartMs / 1000.0 * sampleRate);
            var buffer = new float[1024];
            int pos = Math.Max(0, offsetSample);
            int read;
            while ((read = provider.Read(buffer, 0, buffer.Length)) > 0) {
                for (int i = 0; i < read && pos + i < totalSamples; i++) {
                    mixBuffer[pos + i] += buffer[i];
                }
                pos += read;
            }
        }

        var tmp = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        try {
            WriteSamplesToWav(tmp, mixBuffer, sampleRate);
            File.Move(tmp, outputPath, overwrite: true);
        } finally {
            TryDeleteFile(tmp, "清理合并临时文件", job.JobId);
        }
    }

    /// <summary>
    /// 从各 phrase 的 pitchesBeforeDeviation 数组中提取音高曲线（不含 PITD），
    /// 转为前端可用的 {tick, pitch} 格式。
    /// 使用 pitchesBeforeDeviation 而非 pitches，是因为前端需要纯净的基础音高
    /// 来正确计算画笔偏差（PITD），避免二次画笔时出现双重计算。
    /// </summary>
    private static void ExtractPitchCurve(SynthesisJob job, List<UVoicePart> voiceParts) {
        var points = new List<Models.PitchPoint>();
        foreach (var part in voiceParts) {
            foreach (var phrase in part.renderPhrases) {
                // 优先使用 pitchesBeforeDeviation（不含 PITD），回退到 pitches
                var src = phrase.pitchesBeforeDeviation ?? phrase.pitches;
                if (src == null || src.Length == 0) continue;
                int startTick = phrase.position - phrase.leading;
                for (int i = 0; i < src.Length; i++) {
                    float pitchCents = src[i];
                    if (pitchCents <= 0) continue;
                    int tick = startTick + i * 5;
                    float midiPitch = pitchCents / 100f;
                    points.Add(new Models.PitchPoint { Tick = tick, Pitch = midiPitch });
                }
            }
        }
        points.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        job.PitchCurve = points;
        Log.Information("Job {JobId}: extracted {Count} pitch points (before deviation).", job.JobId, points.Count);
    }

    private void ApplyAutoPitch(SynthesisJob job, UProject project, List<UVoicePart> voiceParts, IRenderer renderer, CancellationToken token) {
        var allPhrases = voiceParts.SelectMany(p => p.renderPhrases).ToList();
        float minPitD = -1200;
        if (project.expressions.TryGetValue(Ustx.PITD, out var pitdDescriptor))
            minPitD = pitdDescriptor.min;

        for (int ph_i = 0; ph_i < allPhrases.Count; ph_i++) {
            token.ThrowIfCancellationRequested();
            job.Progress = $"Predicting pitch ({ph_i + 1}/{allPhrases.Count})...";
            var phrase = allPhrases[ph_i];
            try {
                var pitchResult = renderer.LoadRenderedPitch(phrase);
                if (pitchResult == null) continue;

                var part = voiceParts.First(p => p.renderPhrases.Contains(phrase));
                var pitchCurve = part.curves.FirstOrDefault(c => c.abbr == Ustx.PITD);
                if (pitchCurve == null && pitdDescriptor != null) {
                    pitchCurve = new UCurve(pitdDescriptor);
                    part.curves.Add(pitchCurve);
                }
                if (pitchCurve == null) continue;

                int? lastX = null, lastY = null;
                for (int i = 0; i < pitchResult.tones.Length; i++) {
                    if (pitchResult.tones[i] < 0) continue;
                    int x = phrase.position - part.position + (int)pitchResult.ticks[i];
                    if (pitchResult.ticks[i] < 0) {
                        if (i + 1 < pitchResult.ticks.Length && pitchResult.ticks[i + 1] > 0) { }
                        else continue;
                    }
                    if (x >= phrase.position + phrase.duration)
                        i = pitchResult.tones.Length - 1;
                    int pitchIndex = Math.Clamp(
                        (x - (phrase.position - part.position - phrase.leading)) / 5,
                        0, phrase.pitches.Length - 1);
                    float basePitch = phrase.pitchesBeforeDeviation[pitchIndex];
                    int y = (int)(pitchResult.tones[i] * 100 - basePitch);
                    lastX ??= x;
                    lastY ??= y;
                    if (y > minPitD)
                        pitchCurve.Set(x, y, lastX.Value, lastY.Value);
                    lastX = x;
                    lastY = y;
                }
            } catch (Exception ex) {
                Log.Warning("Phrase {Index} pitch prediction failed: {Error}", ph_i + 1, ex.Message);
            }
        }

        foreach (var part in voiceParts) {
            var pitchCurve = part.curves.FirstOrDefault(c => c.abbr == Ustx.PITD);
            pitchCurve?.Simplify();
        }

        project.Validate(new ValidateOptions { SkipPhonemizer = true });
    }

    private static List<KeyValuePair<int, int>> ToSortedPitchPoints(IEnumerable<KeyValuePair<int, int>> points) {
        return points
            .Where(kv => kv.Key >= 0)
            .GroupBy(kv => kv.Key)
            .Select(group => new KeyValuePair<int, int>(group.Key, group.Last().Value))
            .OrderBy(kv => kv.Key)
            .ToList();
    }

    private static bool PitchPointsEqual(IReadOnlyList<KeyValuePair<int, int>> left, IReadOnlyList<KeyValuePair<int, int>> right) {
        if (left.Count != right.Count) {
            return false;
        }
        for (int i = 0; i < left.Count; i++) {
            if (!left[i].Equals(right[i])) {
                return false;
            }
        }
        return true;
    }

    private static void AddTickCandidate(List<int> candidates, IReadOnlyList<KeyValuePair<int, int>> points, int index) {
        if (index >= 0 && index < points.Count) {
            candidates.Add(points[index].Key);
        }
    }

    private static (int StartTick, int EndTick)? ComputeChangedPitchRange(
        IReadOnlyList<KeyValuePair<int, int>> oldPoints,
        IReadOnlyList<KeyValuePair<int, int>> newPoints) {
        if (PitchPointsEqual(oldPoints, newPoints)) {
            return null;
        }

        int prefix = 0;
        int common = Math.Min(oldPoints.Count, newPoints.Count);
        while (prefix < common && oldPoints[prefix].Equals(newPoints[prefix])) {
            prefix++;
        }

        int oldSuffix = oldPoints.Count - 1;
        int newSuffix = newPoints.Count - 1;
        while (oldSuffix >= prefix && newSuffix >= prefix && oldPoints[oldSuffix].Equals(newPoints[newSuffix])) {
            oldSuffix--;
            newSuffix--;
        }

        var candidates = new List<int>();
        AddTickCandidate(candidates, oldPoints, prefix - 1);
        AddTickCandidate(candidates, oldPoints, prefix);
        AddTickCandidate(candidates, oldPoints, oldSuffix);
        AddTickCandidate(candidates, oldPoints, oldSuffix + 1);
        AddTickCandidate(candidates, newPoints, prefix - 1);
        AddTickCandidate(candidates, newPoints, prefix);
        AddTickCandidate(candidates, newPoints, newSuffix);
        AddTickCandidate(candidates, newPoints, newSuffix + 1);

        if (candidates.Count == 0) {
            return null;
        }

        return (candidates.Min(), candidates.Max());
    }

    private static void ReplacePitchDeviationCurve(
        UVoicePart part,
        UCurve pitchCurve,
        UExpressionDescriptor descriptor,
        IReadOnlyList<KeyValuePair<int, int>> points) {
        var localPoints = new SortedDictionary<int, int>();
        int minCent = (int)Math.Round(descriptor.min);
        int maxCent = (int)Math.Round(descriptor.max);

        foreach (var point in points) {
            if (point.Key < part.position || point.Key > part.End) {
                continue;
            }

            int localTick = (int)Math.Round((point.Key - part.position) / (double)UCurve.interval) * UCurve.interval;
            localTick = Math.Max(0, localTick);
            localPoints[localTick] = Math.Clamp(point.Value, minCent, maxCent);
        }

        pitchCurve.descriptor = descriptor;
        pitchCurve.abbr = descriptor.abbr;
        pitchCurve.xs = localPoints.Keys.ToList();
        pitchCurve.ys = localPoints.Values.ToList();
    }

    private static string BuildNoteKey(int position, int duration, int tone) {
        return $"{position}:{duration}:{tone}";
    }

    private static PitchPointShape ParsePitchPointShape(string? shape) {
        return Enum.TryParse<PitchPointShape>(shape ?? string.Empty, true, out var parsed)
            ? parsed
            : PitchPointShape.io;
    }

    private static UPitch BuildPitchData(NotePitchData pitchData, UPitch? current = null) {
        var pitch = current?.Clone() ?? new UPitch();
        pitch.snapFirst = pitchData.SnapFirst;
        pitch.data = (pitchData.Data ?? new List<NotePitchPointData>())
            .OrderBy(point => point.X)
            .Select(point => new OpenUtau.Core.Ustx.PitchPoint(point.X, point.Y, ParsePitchPointShape(point.Shape)))
            .ToList();
        return pitch;
    }

    private static UVibrato BuildVibratoData(NoteVibratoData vibratoData, UVibrato? current = null) {
        var vibrato = current?.Clone() ?? new UVibrato();
        vibrato.length = vibratoData.Length;
        vibrato.period = vibratoData.Period;
        vibrato.depth = vibratoData.Depth;
        vibrato.@in = vibratoData.In;
        vibrato.@out = vibratoData.Out;
        vibrato.shift = vibratoData.Shift;
        vibrato.drift = vibratoData.Drift;
        vibrato.volLink = vibratoData.VolLink;
        return vibrato;
    }

    private static List<NoteParamsEdit> ConvertNoteParamsToInternalPpq(IEnumerable<NoteParamsEdit> updates, int sourcePpq) {
        int safePpq = sourcePpq > 0 ? sourcePpq : 480;
        if (safePpq == 480) {
            return updates.Select(update => new NoteParamsEdit {
                Position = update.Position,
                Duration = Math.Max(1, update.Duration),
                Tone = update.Tone,
                Tuning = update.Tuning,
                Pitch = update.Pitch,
                Vibrato = update.Vibrato,
                ClearPitchDeviation = update.ClearPitchDeviation,
            }).ToList();
        }
        return updates.Select(update => new NoteParamsEdit {
            Position = update.Position * 480 / safePpq,
            Duration = Math.Max(1, update.Duration * 480 / safePpq),
            Tone = update.Tone,
            Tuning = update.Tuning,
            Pitch = update.Pitch,
            Vibrato = update.Vibrato,
            ClearPitchDeviation = update.ClearPitchDeviation,
        }).ToList();
    }

    private static List<(int StartTick, int EndTick)> MergeTickRanges(IEnumerable<(int StartTick, int EndTick)> ranges) {
        var sorted = ranges
            .Select(range => (
                StartTick: Math.Max(0, Math.Min(range.StartTick, range.EndTick)),
                EndTick: Math.Max(range.StartTick, range.EndTick)))
            .OrderBy(range => range.StartTick)
            .ToList();
        if (sorted.Count == 0) {
            return new List<(int StartTick, int EndTick)>();
        }
        var merged = new List<(int StartTick, int EndTick)> { sorted[0] };
        for (int index = 1; index < sorted.Count; index++) {
            var current = sorted[index];
            var previous = merged[^1];
            if (current.StartTick <= previous.EndTick) {
                merged[^1] = (previous.StartTick, Math.Max(previous.EndTick, current.EndTick));
            } else {
                merged.Add(current);
            }
        }
        return merged;
    }

    private static Dictionary<string, Queue<(UVoicePart Part, UNote Note)>> BuildNoteTargetLookup(List<UVoicePart> voiceParts) {
        var lookup = new Dictionary<string, Queue<(UVoicePart Part, UNote Note)>>();
        foreach (var part in voiceParts) {
            foreach (var note in part.notes.OrderBy(note => note.position).ThenBy(note => note.tone)) {
                var key = BuildNoteKey(part.position + note.position, note.duration, note.tone);
                if (!lookup.TryGetValue(key, out var queue)) {
                    queue = new Queue<(UVoicePart Part, UNote Note)>();
                    lookup[key] = queue;
                }
                queue.Enqueue((part, note));
            }
        }
        return lookup;
    }

    private void ClearPitchDeviationRanges(UProject project, List<UVoicePart> voiceParts, IEnumerable<(int StartTick, int EndTick)> ranges) {
        if (!project.expressions.TryGetValue(Ustx.PITD, out var pitdDescriptor)) {
            return;
        }
        var mergedRanges = MergeTickRanges(ranges);
        if (mergedRanges.Count == 0) {
            return;
        }

        foreach (var part in voiceParts) {
            var pitchCurve = part.curves.FirstOrDefault(curve => curve.abbr == Ustx.PITD);
            if (pitchCurve == null) {
                continue;
            }

            var nextPoints = pitchCurve.xs
                .Zip(pitchCurve.ys, (x, y) => new KeyValuePair<int, int>(part.position + x, y))
                .Where(point => !mergedRanges.Any(range => point.Key >= range.StartTick && point.Key <= range.EndTick))
                .ToList();

            foreach (var range in mergedRanges) {
                int start = Math.Max(part.position, range.StartTick);
                int end = Math.Min(part.End, range.EndTick);
                if (end < start) {
                    continue;
                }
                nextPoints.Add(new KeyValuePair<int, int>(start, 0));
                nextPoints.Add(new KeyValuePair<int, int>(end, 0));
            }

            ReplacePitchDeviationCurve(part, pitchCurve, pitdDescriptor, ToSortedPitchPoints(nextPoints));
        }
    }

    private List<(int StartTick, int EndTick)> ApplyNoteParamsToNotes(
        SynthesisJob job,
        List<UVoicePart> voiceParts,
        List<NoteParamsEdit> updates,
        bool clearPitchDeviation) {
        var lookup = BuildNoteTargetLookup(voiceParts);
        var affectedRanges = new List<(int StartTick, int EndTick)>();
        bool shouldClearPitchDeviation = false;

        foreach (var update in updates) {
            var key = BuildNoteKey(update.Position, update.Duration, update.Tone);
            if (!lookup.TryGetValue(key, out var queue) || queue.Count == 0) {
                Log.Warning("Job {JobId}: note-params target not found for {Key}", job.JobId, key);
                continue;
            }

            var (part, note) = queue.Dequeue();
            if (update.Tuning.HasValue) {
                note.tuning = update.Tuning.Value;
            }
            if (update.Pitch != null) {
                note.pitch = BuildPitchData(update.Pitch, note.pitch);
            }
            if (update.Vibrato != null) {
                note.vibrato = BuildVibratoData(update.Vibrato, note.vibrato);
            }

            affectedRanges.Add((part.position + note.position, part.position + note.End));
            shouldClearPitchDeviation |= clearPitchDeviation || update.ClearPitchDeviation;
        }

        var mergedRanges = MergeTickRanges(affectedRanges);
        if (shouldClearPitchDeviation && job.Project != null && mergedRanges.Count > 0) {
            ClearPitchDeviationRanges(job.Project, voiceParts, mergedRanges);
        }
        return mergedRanges;
    }

    private static List<int> CollectAffectedPhraseIndices(List<RenderPhrase> allPhrases, IEnumerable<(int StartTick, int EndTick)> ranges) {
        var mergedRanges = MergeTickRanges(ranges);
        var affected = new List<int>();
        for (int index = 0; index < allPhrases.Count; index++) {
            var phrase = allPhrases[index];
            int phraseStart = phrase.position - phrase.leading;
            int phraseEnd = phrase.position + phrase.duration;
            if (mergedRanges.Any(range => phraseEnd >= range.StartTick && phraseStart <= range.EndTick)) {
                affected.Add(index);
            }
        }
        return affected;
    }

    /// <summary>
    /// 接收前端的 PITD 偏移数据，写入 UCurve，重新 Validate 并重渲染受影响的短语
    /// </summary>
    public void ApplyPitchDeviationAndRerender(SynthesisJob job, Dictionary<int, int> deviation, out List<int> affectedOut) {
        using var editScope = BeginEdit(job);
        affectedOut = new List<int>();
        if (job.Project == null || job.VoiceParts == null || job.AllPhrases == null || job.Renderer == null) {
            Log.Warning("Job {JobId}: no render context for pitch re-render.", job.JobId);
            return;
        }

        string previousStatus = job.Status;
        string? previousProgress = job.Progress;
        bool phaseStateResolved = false;
        EnterInteractivePreparationPhase(job, "Waiting for current render to yield...");

        try {
            var project = job.Project;
            var voiceParts = job.VoiceParts;
            var currentDeviation = GetPitchDeviation(job);
            var oldPoints = ToSortedPitchPoints(currentDeviation.xs.Zip(currentDeviation.ys, (x, y) => new KeyValuePair<int, int>(x, y)));
            var newPoints = ToSortedPitchPoints(deviation);
            var changedRange = ComputeChangedPitchRange(oldPoints, newPoints);

            if (changedRange == null) {
                Log.Information("Job {JobId}: pitch edit is a no-op, skipped.", job.JobId);
                return;
            }

            if (!project.expressions.TryGetValue(Ustx.PITD, out var pitdDescriptor)) {
                Log.Warning("Job {JobId}: PITD descriptor missing, cannot apply pitch edit.", job.JobId);
                return;
            }

            foreach (var part in voiceParts) {
                var pitchCurve = part.curves.FirstOrDefault(c => c.abbr == Ustx.PITD);
                if (pitchCurve == null) {
                    pitchCurve = new UCurve(pitdDescriptor);
                    part.curves.Add(pitchCurve);
                }
                ReplacePitchDeviationCurve(part, pitchCurve, pitdDescriptor, newPoints);
            }

            // 重新 Validate 让 pitches 数组更新
            job.Progress = "Refreshing pitch curves...";
            project.Validate(new ValidateOptions { SkipPhonemizer = true });

            // 重新获取 allPhrases（Validate 后可能重建）
            var allPhrases = voiceParts
                .SelectMany(p => p.renderPhrases)
                .OrderBy(p => p.positionMs)
                .ToList();
            job.AllPhrases = allPhrases;

            // 更新 pitch curve 数据
            ExtractPitchCurve(job, voiceParts);

            var affectedIndices = new List<int>();
            for (int i = 0; i < allPhrases.Count; i++) {
                var phrase = allPhrases[i];
                int phraseStart = phrase.position - phrase.leading;
                int phraseEnd = phrase.position + phrase.duration;
                if (phraseEnd >= changedRange.Value.StartTick && phraseStart <= changedRange.Value.EndTick) {
                    affectedIndices.Add(i);
                }
            }

            if (affectedIndices.Count == 0) {
                RestoreInteractivePhaseState(job, previousStatus, previousProgress);
                phaseStateResolved = true;
                return;
            }
            affectedOut = affectedIndices;

            // 通过操作 RenderedSet 让 RenderPhrases 循环重新渲染受影响的 phrase
            lock (job.RenderLock) {
                foreach (int idx in affectedIndices) {
                    job.RenderedSet.Remove(idx);
                    if (idx < job.Phrases!.Count) {
                        job.Phrases[idx].Status = "pending";
                    }
                }
                job.PriorityPhraseIndex = affectedIndices.Min();
            }

            TransitionToBackgroundRenderPhase(job, affectedIndices.Count, allPhrases.Count);
            phaseStateResolved = true;
        } finally {
            if (!phaseStateResolved) {
                RestoreInteractivePhaseState(job, previousStatus, previousProgress);
            }
        }
    }

    /// <summary>
    /// 增量编辑音符：直接操作内存中的 UProject，重新音素化，
    /// 只对受影响的短语重新音高预测+渲染。PITD 曲线保留不动。
    /// </summary>
    public void ApplyNoteParamsAndRerender(SynthesisJob job, List<NoteParamsEdit> updates, out List<int> affectedOut) {
        using var editScope = BeginEdit(job);
        affectedOut = new List<int>();
        if (job.Project == null || job.VoiceParts == null || job.AllPhrases == null || job.Renderer == null) {
            Log.Warning("Job {JobId}: no render context for note-params re-render.", job.JobId);
            return;
        }

        string previousStatus = job.Status;
        string? previousProgress = job.Progress;
        bool phaseStateResolved = false;
        EnterInteractivePreparationPhase(job, "Waiting for current render to yield...");

        try {
            var project = job.Project;
            var voiceParts = job.VoiceParts;
            var affectedRanges = ApplyNoteParamsToNotes(job, voiceParts, updates, clearPitchDeviation: false);
            if (affectedRanges.Count == 0) {
                Log.Information("Job {JobId}: note-params edit is a no-op, skipped.", job.JobId);
                return;
            }

            job.Progress = "Refreshing note parameters...";
            project.Validate(new ValidateOptions { SkipPhonemizer = true });

            var allPhrases = CollectAllPhrases(voiceParts);
            job.AllPhrases = allPhrases;
            ExtractPitchCurve(job, voiceParts);

            var affectedIndices = CollectAffectedPhraseIndices(allPhrases, affectedRanges);
            if (affectedIndices.Count == 0) {
                RestoreInteractivePhaseState(job, previousStatus, previousProgress);
                phaseStateResolved = true;
                return;
            }
            affectedOut = affectedIndices;

            lock (job.RenderLock) {
                foreach (int idx in affectedIndices) {
                    job.RenderedSet.Remove(idx);
                    if (job.Phrases != null && idx < job.Phrases.Count) {
                        job.Phrases[idx].Status = "pending";
                        job.Phrases[idx].Error = null;
                    }
                }
                job.PriorityPhraseIndex = affectedIndices.Min();
            }

            TransitionToBackgroundRenderPhase(job, affectedIndices.Count, allPhrases.Count);
            phaseStateResolved = true;
        } finally {
            if (!phaseStateResolved) {
                RestoreInteractivePhaseState(job, previousStatus, previousProgress);
            }
        }
    }

    public void ApplyNoteEdits(SynthesisJob job, List<NoteEdit> edits, out List<int> affectedOut) {
        affectedOut = new List<int>();
        try {
            ApplyNoteEditsInner(job, edits, out affectedOut);
        } catch (Exception ex) {
            Log.Error(ex, "[edit-notes] FULL EXCEPTION in ApplyNoteEdits");
            throw;  // 让 Controller 的 catch 也能拿到
        }
    }

    private void ApplyNoteEditsInner(SynthesisJob job, List<NoteEdit> edits, out List<int> affectedOut) {
        using var editScope = BeginEdit(job);
        affectedOut = new List<int>();
        if (job.Project == null || job.VoiceParts == null || job.Renderer == null) {
            Log.Warning("Job {JobId}: no render context for note edit.", job.JobId);
            return;
        }

        string previousStatus = job.Status;
        string? previousProgress = job.Progress;
        bool phaseStateResolved = false;
        EnterInteractivePreparationPhase(job, "Waiting for current render to yield...");
        Log.Information("[edit-notes] paused render loop and interrupted current phrase.");

        try {  // finally 里开门，确保异常时也恢复

        var project = job.Project;
        var voiceParts = job.VoiceParts;
        var lyricOnlyEdit = IsLyricOnlyEdit(edits);
        var originalPhraseCount = job.AllPhrases?.Count ?? 0;
        var originalLyricsByNote = new Dictionary<UNote, string>();


        // 对每个 part 应用编辑
        foreach (var part in voiceParts) {
            Log.Information("[edit-notes] part.position={PartPos}, notes count={Count}", part.position, part.notes.Count);
            foreach (var edit in edits) {
                // 前端已将 tick 从 state.ppq 转为 480 PPQ，这里直接使用
                int pos480 = edit.Position;
                int dur480 = edit.Duration;
                int relativePos = pos480 - part.position;

                Log.Information("[edit-notes] action={Action} pos480={Pos480} relativePos={RelPos} dur480={Dur480} tone={Tone}",
                    edit.Action, pos480, relativePos, dur480, edit.Tone);

                switch (edit.Action) {
                    case "add": {
                        var note = UNote.Create();
                        note.position = relativePos;
                        note.duration = dur480;
                        note.tone = edit.Tone;
                        note.lyric = edit.Lyric ?? "a";
                        lock (part) { part.notes.Add(note); }
                        Log.Information("[edit-notes] ADD: created note at relPos={Pos} dur={Dur} tone={Tone}", relativePos, dur480, edit.Tone);
                        break;
                    }
                    case "remove": {
                        lock (part) {
                            var match = part.notes.FirstOrDefault(n =>
                                n.position == relativePos
                                && n.tone == edit.Tone);
                            Log.Information("[edit-notes] REMOVE: match={Found} (looking for relPos={Pos} tone={Tone})",
                                match != null ? "YES" : "NO", relativePos, edit.Tone);
                            if (match != null) part.notes.Remove(match);
                        }
                        break;
                    }
                    case "move": {
                        int newPos480 = edit.NewPosition ?? edit.Position;
                        int newTone = edit.NewTone ?? edit.Tone;
                        lock (part) {
                            var match = part.notes.FirstOrDefault(n =>
                                n.position == relativePos
                                && n.tone == edit.Tone);
                            Log.Information("[edit-notes] MOVE: match={Found} (looking for relPos={Pos} tone={Tone}) -> newRelPos={NewPos} newTone={NewTone}",
                                match != null ? "YES" : "NO", relativePos, edit.Tone,
                                newPos480 - part.position, newTone);
                            if (match != null) {
                                part.notes.Remove(match);
                                match.position = newPos480 - part.position;
                                match.tone = newTone;
                                part.notes.Add(match);
                            }
                        }
                        break;
                    }
                    case "resize": {
                        lock (part) {
                            var match = part.notes.FirstOrDefault(n =>
                                n.position == pos480 - part.position
                                && n.tone == edit.Tone);
                            if (match != null) {
                                match.duration = dur480;
                            }
                        }
                        break;
                    }
                    case "lyric": {
                        lock (part) {
                            var match = part.notes.FirstOrDefault(n =>
                                n.position == pos480 - part.position
                                && n.tone == edit.Tone);
                            if (match != null) {
                                if (lyricOnlyEdit && !originalLyricsByNote.ContainsKey(match)) {
                                    originalLyricsByNote[match] = match.lyric;
                                }
                                match.lyric = edit.Lyric ?? "a";
                            }
                        }
                        break;
                    }
                }
            }
        }

        // 移动保留原时长，按修改后的实际音符检查，再启动音素化。
        job.ValidateEditedNotes?.Invoke();
        // 重新音素化 + 重建 renderPhrases
        Log.Information("Job {JobId}: ValidateFull after note edits...", job.JobId);
        job.Progress = "Phonemizing...";
        project.ValidateFull();

        // 等待音素化完成
        WaitForPhonemization(voiceParts, 60, 500, "edit-notes");
        project.Validate(new ValidateOptions { SkipPhonemizer = true });

        // 重建 allPhrases 和 Phrases 列表
        var allPhrases = CollectAllPhrases(voiceParts);

        Log.Information("[edit-notes] after ValidateFull: old phrases={Old}, new phrases={New}",
            originalPhraseCount, allPhrases.Count);
        if (lyricOnlyEdit) {
            EnsureLyricEditPreservesStructure(job, edits, voiceParts, allPhrases, originalPhraseCount, originalLyricsByNote);
        }

        var previous = job.AllPhrases;
        var sync = SyncPhonemeTimingPhraseJobs(job, allPhrases);
        // 每次校验都会重建对象，按音符和音素内容比较，避免时间轴版本号导致全曲失效。
        var changed = new HashSet<int>(sync.ChangedIndices);
        if (lyricOnlyEdit && previous?.Count == allPhrases.Count && !sync.StructureChanged) {
            for (int i = 0; i < allPhrases.Count; i++) {
                var before = previous[i];
                var after = allPhrases[i];
                if (before.position != after.position ||
                    !before.notes.Select(n => (n.position, n.duration, n.tone, n.lyric))
                        .SequenceEqual(after.notes.Select(n => (n.position, n.duration, n.tone, n.lyric))) ||
                    !before.phones.Select(p => (p.position, p.hash))
                        .SequenceEqual(after.phones.Select(p => (p.position, p.hash)))) {
                    changed.Add(i);
                }
            }
        }
        job.AllPhrases = allPhrases;
        var affectedIndices = QueueNoteChanges(job, changed, !lyricOnlyEdit || sync.StructureChanged ||
            previous?.Count != allPhrases.Count);
        CleanupJobOutputArtifacts(job.JobId, CollectReferencedPhraseOutputPaths(job));

        Log.Information("改词后重新预测音高并渲染 {Count} 个短语，索引为 [{Indices}]",
            affectedIndices.Count, string.Join(", ", affectedIndices));

        // 对受影响的 phrase 重新音高预测
        var renderer = job.Renderer;
        if (renderer.SupportsRenderPitch && affectedIndices.Count > 0) {
            float minPitD = -1200;
            if (project.expressions.TryGetValue(Ustx.PITD, out var pitdDescriptor))
                minPitD = pitdDescriptor.min;

            for (int affectedIndex = 0; affectedIndex < affectedIndices.Count; affectedIndex++) {
                int idx = affectedIndices[affectedIndex];
                try {
                    if (idx >= allPhrases.Count) continue;
                    var phrase = allPhrases[idx];
                    job.Progress = $"Predicting pitch ({affectedIndex + 1}/{affectedIndices.Count})...";

                    // 跳过 pitches 数组为空的短语（新分割出的短语可能尚未填充）
                    if (phrase.pitches == null || phrase.pitches.Length == 0 ||
                        phrase.pitchesBeforeDeviation == null || phrase.pitchesBeforeDeviation.Length == 0) {
                        Log.Information("Job {JobId}: phrase {Idx} has empty pitches array, skipping pitch prediction.", job.JobId, idx);
                        continue;
                    }

                    var pitchResult = renderer.LoadRenderedPitch(phrase);
                    if (pitchResult == null) continue;

                    var thePart = voiceParts.FirstOrDefault(p => p.renderPhrases.Contains(phrase));
                    if (thePart == null) {
                        Log.Warning("Job {JobId}: phrase {Idx} not found in any voice part, skipping.", job.JobId, idx);
                        continue;
                    }

                    var pitchCurve = thePart.curves.FirstOrDefault(c => c.abbr == Ustx.PITD);
                    if (pitchCurve == null && pitdDescriptor != null) {
                        pitchCurve = new UCurve(pitdDescriptor);
                        thePart.curves.Add(pitchCurve);
                    }
                    if (pitchCurve == null) continue;

                    // 清除这个 phrase 范围内的旧自动音高（但保留用户手画的 PITD）
                    // 注意：这里不清除，而是用新预测覆盖
                    int? lastX = null, lastY = null;
                    for (int i = 0; i < pitchResult.tones.Length; i++) {
                        if (pitchResult.tones[i] < 0) continue;
                        int x = phrase.position - thePart.position + (int)pitchResult.ticks[i];
                        if (pitchResult.ticks[i] < 0) {
                            if (i + 1 < pitchResult.ticks.Length && pitchResult.ticks[i + 1] > 0) { }
                            else continue;
                        }
                        if (x >= phrase.position + phrase.duration) break;
                        int pitchIndex = Math.Clamp(
                            (x - (phrase.position - thePart.position - phrase.leading)) / 5,
                            0, phrase.pitches.Length - 1);
                        if (pitchIndex < 0 || pitchIndex >= phrase.pitchesBeforeDeviation.Length) continue;
                        float basePitch = phrase.pitchesBeforeDeviation[pitchIndex];
                        int y = (int)(pitchResult.tones[i] * 100 - basePitch);
                        lastX ??= x;
                        lastY ??= y;
                        if (y > minPitD)
                            pitchCurve.Set(x, y, lastX.Value, lastY.Value);
                        lastX = x;
                        lastY = y;
                    }
                } catch (Exception ex) {
                    Log.Warning("Job {JobId}: pitch prediction for phrase {Idx} failed: {Error}",
                        job.JobId, idx, ex.Message);
                }
            }

            foreach (var part in voiceParts) {
                var pc = part.curves.FirstOrDefault(c => c.abbr == Ustx.PITD);
                pc?.Simplify();
            }
            project.Validate(new ValidateOptions { SkipPhonemizer = true });

            // 刷新 allPhrases（Validate 后可能重建 RenderPhrase 对象）
            allPhrases = CollectAllPhrases(voiceParts);
            job.AllPhrases = allPhrases;
        }

        // 更新 pitch curve
        ExtractPitchCurve(job, voiceParts);
        // 只返回真正因编辑而受影响的 indices 给前端（不包含孤儿 phrase）
        affectedOut = affectedIndices;
        TransitionToBackgroundRenderPhase(job, affectedIndices.Count, allPhrases.Count);
        phaseStateResolved = true;

        Log.Information("Job {JobId}: note edit applied, {Affected}/{Total} phrases will be re-rendered by RenderPhrases loop.",
            job.JobId, affectedIndices.Count, allPhrases.Count);

        } finally {
            if (!phaseStateResolved) {
                RestoreInteractivePhaseState(job, previousStatus, previousProgress);
            }
        }
    }

    internal static List<int> QueueNoteChanges(SynthesisJob job, IEnumerable<int> changed, bool rebuild) {
        lock (job.RenderLock) {
            var count = job.Phrases!.Count;
            // 相邻短语的起首辅音可能借用上一句的尾部时长；同时纳入此前失败或未产出的短语。
            var failedOrIncomplete = Enumerable.Range(0, count).Where(i =>
                string.Equals(job.Phrases[i].Status, "failed", StringComparison.OrdinalIgnoreCase) ||
                (job.RenderedSet.Contains(i) && !string.Equals(job.Phrases[i].Status, "completed", StringComparison.OrdinalIgnoreCase)));
            var affected = rebuild ? Enumerable.Range(0, count).ToList() :
                changed.SelectMany(i => new[] { i - 1, i, i + 1 })
                    .Concat(failedOrIncomplete)
                    .Where(i => i >= 0 && i < count).Distinct().Order().ToList();
            if (rebuild) job.RenderedSet.Clear();
            QueuePhonemeTimingRerender(job, affected);
            return affected;
        }
    }

    private static List<RenderPhrase> CollectAllPhrases(List<UVoicePart> voiceParts) {
        return voiceParts
            .SelectMany(part => part.renderPhrases)
            .OrderBy(phrase => phrase.positionMs)
            .ToList();
    }

    private static int CountRenderedNotes(IEnumerable<RenderPhrase>? phrases) {
        return phrases?.Sum(phrase => phrase.notes.Length) ?? 0;
    }

    private static bool IsLyricOnlyEdit(List<NoteEdit> edits) {
        return edits.Count > 0 && edits.All(edit => edit.Action == "lyric");
    }

    private static HashSet<string> BuildEditNoteKeys(IEnumerable<NoteEdit> edits) {
        return edits
            .Select(edit => $"{edit.Position}:{edit.Duration}:{edit.Tone}")
            .ToHashSet(StringComparer.Ordinal);
    }

    private static HashSet<string> BuildPhraseNoteKeys(IEnumerable<RenderPhrase> phrases) {
        return phrases
            .SelectMany(phrase => phrase.notes.Select(note => $"{phrase.position + note.position}:{note.duration}:{note.tone}"))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static void RestoreLyrics(Dictionary<UNote, string> originalLyricsByNote) {
        foreach (var entry in originalLyricsByNote) {
            entry.Key.lyric = entry.Value;
        }
    }

    private static void WaitForPhonemization(List<UVoicePart> voiceParts, int maxWaits, int delayMs, string context, CancellationToken token = default) {
        for (int wait = 0; wait < maxWaits; wait++) {
            if (voiceParts.All(part => part.PhonemesUpToDate)) {
                return;
            }
            if (token.WaitHandle.WaitOne(delayMs)) token.ThrowIfCancellationRequested();
        }
        throw new TimeoutException($"Phonemization timed out during {context}.");
    }

    private void EnsureLyricEditPreservesStructure(
        SynthesisJob job,
        List<NoteEdit> edits,
        List<UVoicePart> voiceParts,
        List<RenderPhrase> allPhrases,
        int originalPhraseCount,
        Dictionary<UNote, string> originalLyricsByNote) {
        if (job.Project == null || job.AllPhrases == null) {
            return;
        }

        var editedNoteKeys = BuildEditNoteKeys(edits);
        var phraseNoteKeys = BuildPhraseNoteKeys(allPhrases);
        var missingEditedNotes = editedNoteKeys
            .Where(key => !phraseNoteKeys.Contains(key))
            .ToList();

        // 只要被编辑的 note 还在新 phrase 集合里就算编辑成功。
        // phrase count 单独变化（合并 / 拆分）是 OpenUtau 内部按 phoneme 时序切分的副作用：
        // 重新音素化后某些 phoneme 时长被 ML 模型预测得正好对接（例如声母提前到 padding
        // 区让前后两段唱腔在 tick 上连续），渲染层只要 note 没丢就能正常出声。
        // 日语 っ / ー 那种"丢 note"会被 missingEditedNotes 直接拦下，跟 phrase 数无关。
        if (missingEditedNotes.Count == 0) {
            return;
        }

        Log.Warning(
            "[edit-notes] lyric-only edit rejected for job {JobId}: phrases {OldPhraseCount}->{NewPhraseCount}, missing edited notes=[{Missing}]",
            job.JobId,
            originalPhraseCount,
            allPhrases.Count,
            string.Join(", ", missingEditedNotes));

        RestoreLyrics(originalLyricsByNote);
        job.Project.ValidateFull();
        WaitForPhonemization(voiceParts, 60, 500, "lyric-edit rollback");
        job.Project.Validate(new ValidateOptions { SkipPhonemizer = true });
        job.AllPhrases = CollectAllPhrases(voiceParts);

        throw new EditNotesRejectedException(
            $"Lyric edit was rejected because edited notes were dropped during phonemization (missing notes={missingEditedNotes.Count}).");
    }

    private void CleanupOldJobs() {
        var cutoff = DateTime.UtcNow.AddHours(-1);
        DeleteMatchingJobs(job => IsTerminal(job) && (job.CompletedAt ?? job.CreatedAt) < cutoff);
    }

    private void CancelIdleJobs() {
        if (_jobIdleTimeoutSeconds <= 0) return;
        var threshold = DateTime.UtcNow.AddSeconds(-_jobIdleTimeoutSeconds);
        DeleteMatchingJobs(job => !IsTerminal(job) && job.LastHeartbeatAt < threshold);
    }

    private void DeleteMatchingJobs(Func<SynthesisJob, bool> matches) {
        foreach (var job in _jobs.Values) {
            if (!job.EditLock.Wait(0)) continue;
            try {
                lock (job.RenderLock) {
                    if (matches(job)) DeleteJob(job.JobId);
                }
            } finally {
                job.EditLock.Release();
            }
        }
    }

    private static string ResolveRuntimePath(string basePath, string? configuredPath, string defaultRelativePath) {
        if (string.IsNullOrWhiteSpace(configuredPath)) {
            return Path.Combine(basePath, defaultRelativePath);
        }
        if (Path.IsPathRooted(configuredPath)) {
            return configuredPath;
        }
        return Path.GetFullPath(Path.Combine(basePath, configuredPath));
    }
}
