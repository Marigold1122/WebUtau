using DiffSingerApi.Services;
using OpenUtau.Core;
using WebUtau.ServiceCore;

namespace DiffSingerWorker;

public sealed class InferenceWorker(ServiceRuntimeOptions options, SynthesisService engine, RedisJobCoordinator queue,
    S3ArtifactStore files, PostgresJobRepository jobs, ServiceMetrics metrics, ILogger<InferenceWorker> log,
    IHostApplicationLifetime lifetime) : BackgroundService {
    private volatile bool ready;
    private readonly CancellationTokenSource force = new();
    private readonly Dictionary<string, DateTime> hot = new();
    private PublishedVoicebank[] singers = [];

    public async Task<bool> ReadyAsync() {
        if (!ready) return false;
        await Task.WhenAll(queue.PingAsync(), jobs.PingAsync(), files.PingAsync());
        return ready;
    }

    protected override async Task ExecuteAsync(CancellationToken stop) {
        await Task.Yield();
        try {
            if (OperatingSystem.IsLinux()) log.LogInformation("CUDA 动态库路径 {Path}，系统目录存在 {Exists}",
                Environment.GetEnvironmentVariable("LD_LIBRARY_PATH"), Directory.Exists("/usr/local/cuda/lib64"));
            singers = engine.InitializeWorker(options);
            if (singers.Length == 0) throw new InvalidOperationException("未发现可发布的 DiffSinger 声库");
            if (options.RequireGpu || !string.IsNullOrEmpty(options.WarmupVoicebankId)) {
                try { Warmup(stop); }
                catch (Exception ex) when (options.RequireGpu && !stop.IsCancellationRequested) {
                    log.LogError(ex,"GPU 预热失败，保持未就绪并拒绝领单");
                    return;
                }
            }
            await InitializeAsync(async () => {
                await jobs.EnsureSchemaAsync();
                await queue.PingAsync();
                await files.EnsureBucketAsync();
                stop.ThrowIfCancellationRequested();
                await queue.HeartbeatAsync(singers);
            },stop,async (delay,token) => {
                log.LogWarning("初始化依赖暂不可用，将在 {Seconds} 秒后重试",delay.TotalSeconds);
                await Task.Delay(delay,token);
            });
            ready = !stop.IsCancellationRequested;
            var consumers = Enumerable.Range(0, Math.Max(1, options.MaxConcurrentJobs))
                .Select(_ => ConsumeAsync(stop)).ToArray();
            await Task.WhenAll(consumers.Append(MaintainAsync(stop)).Append(CleanAsync(stop)).Append(ReconcileAsync(stop)));
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
        } catch (GpuValidationException ex) when (options.RequireGpu) {
            log.LogError(ex,"CUDA 校验失败，保持未就绪并拒绝领单");
        } catch (Exception ex) {
            log.LogError(ex, "初始化或运行失败，停止宿主");
            lifetime.StopApplication();
        } finally {
            ready = false;
            try { engine.CloseWorker(); }
            finally {
                foreach (var singer in SingerManager.Inst.Singers.Values) singer.FreeMemory();
                OpenUtau.Core.DiffSinger.DiffSingerBasePhonemizer.ClearSharedSessions();
            }
        }
    }

    private static bool Transient(Exception ex) => ex switch {
        Npgsql.NpgsqlException pg => pg.IsTransient,
        StackExchange.Redis.RedisConnectionException or TimeoutException or TaskCanceledException
            or System.Net.Sockets.SocketException or HttpRequestException => true,
        Amazon.Runtime.AmazonServiceException aws => (int)aws.StatusCode is 0 or 408 or 429 or >= 500,
        _ => ex.InnerException != null && Transient(ex.InnerException)
    };

    internal static async Task InitializeAsync(Func<Task> start, CancellationToken stop,
        Func<TimeSpan,CancellationToken,Task> delay) {
        for (var attempt = 1; ; attempt++) {
            stop.ThrowIfCancellationRequested();
            try {
                await start();
                return;
            } catch (Exception ex) when (attempt < 12 && !stop.IsCancellationRequested && Transient(ex)) {
                await delay(TimeSpan.FromSeconds(Math.Min(15,1 << attempt)),stop);
            }
        }
    }

    internal static async Task RecoverAsync(InternetJobRecord job, bool expired,
        Func<InternetJobRecord,Task<QueueRejection?>> enqueue,
        Func<InternetJobRecord,bool,Task<InternetJobRecord?>> abort,
        Func<JobCommandRecord,Task> drop, Func<InternetJobRecord,Task> publish) {
        if (expired && job.Pending != null) {
            var restored = await abort(job,true);
            if (restored != null) {
                await drop(job.Pending);
                await publish(restored);
            }
        } else {
            // 入队脚本在同一原子操作内排除等待中和已持有租约的任务。
            await enqueue(job);
        }
    }

    private async Task ReconcileAsync(CancellationToken stop) {
        while (!stop.IsCancellationRequested) {
            await Task.Delay(TimeSpan.FromSeconds(15),stop);
            try {
                foreach (var (job,expired) in await jobs.ReconcileAsync()) {
                    await RecoverAsync(job,expired,queue.EnqueueAsync,jobs.AbortEditAsync,
                        queue.DropWaitingEditAsync,queue.PublishAsync);
                }
            } catch (Exception ex) { log.LogWarning("任务对账失败 {Type}",ex.GetType().Name); }
        }
    }

    private void Warmup(CancellationToken token) {
        var id = Guid.NewGuid().ToString("N");
        var singer = string.IsNullOrEmpty(options.WarmupVoicebankId) ? singers[0].Id : options.WarmupVoicebankId;
        // 480 PPQ 的单音节短句，包含歌词、开音和关音事件。
        var midi = Convert.FromHexString("4D546864000000060000000101E04D54726B0000001200FF05016100903C648360803C0000FF2F00");
        try {
            var job = engine.Prepare(new(id,"",singer,"ZH","",null),midi,token);
            engine.Render(job,token);
            if (job.Status != "completed" || string.IsNullOrEmpty(job.OutputPath) || !File.Exists(job.OutputPath) || new FileInfo(job.OutputPath).Length <= 44) {
                var detail = job.Error ?? job.Phrases?.FirstOrDefault(p => !string.IsNullOrEmpty(p.Error))?.Error ?? "无错误详情";
                throw new InvalidOperationException($"声库模型预热未生成音频 (status={job.Status}, error={detail})");
            }
        } finally { engine.Forget(id); }
    }

    private async Task MaintainAsync(CancellationToken stop) {
        while (!stop.IsCancellationRequested) {
            await Task.Delay(8000,stop);
            try {
                await Task.WhenAll(jobs.PingAsync(),files.PingAsync());
                if (stop.IsCancellationRequested) return;
                await queue.HeartbeatAsync(singers);
                ready = !stop.IsCancellationRequested;
            } catch (Exception ex) {
                ready = false;
                log.LogWarning("基础设施检查失败 {Type}",ex.GetType().Name);
            }
        }
    }

    private async Task CleanAsync(CancellationToken stop) {
        while (!stop.IsCancellationRequested) {
            try {
                string[] cached;
                lock (hot) cached = hot.Keys.ToArray();
                foreach (var id in cached) {
                    if (await queue.CancelledAsync(id)) {
                        lock (hot) if (hot.ContainsKey(id)) Evict(id);
                    }
                }
                lock (hot) {
                    foreach (var id in hot.Where(p => p.Value < DateTime.UtcNow.AddHours(-options.JobRetentionHours)).Select(p => p.Key).ToArray())
                        Evict(id);
                }
                foreach (var (id,owner) in await jobs.ExpiredAsync()) {
                    await queue.CancelAsync(id);
                    await files.DeletePrefixAsync(id+"/");
                    await jobs.DeleteAsync(id,owner);
                    lock (hot) if (hot.ContainsKey(id)) Evict(id);
                }
            } catch (Exception ex) { log.LogWarning("清理失败 {Type}",ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromMinutes(1),stop);
        }
    }

    private void Evict(string id) {
        hot.Remove(id);
        engine.Forget(id);
    }

    internal static bool Supports(PublishedVoicebank[] available, InternetJobRecord job) =>
        available.Any(s => s.Id == job.SingerId);

    private async Task ConsumeAsync(CancellationToken stop) {
        while (!stop.IsCancellationRequested) {
            try {
                var claim = ready ? await queue.TakeAsync() : null;
                if (claim == null) { await Task.Delay(350,stop); continue; }
                var original = await jobs.GetAsync(claim.JobId,claim.OwnerId);
                if (original?.Active != true) {
                    await queue.ReleaseAsync(claim);
                    continue;
                }
                if (!Supports(singers,original)) {
                    await queue.RequeueAsync(claim,original.Pending != null);
                    await Task.Delay(500,stop);
                    continue;
                }
                lock (hot) hot.Remove(claim.JobId);
                var run = new RenderExecution(engine,options,jobs,queue,files,metrics,log);
                bool keep;
                try { keep = await run.ExecuteAsync(claim,original,force.Token); }
                catch {
                    // 未能持久化结果时让租约超时再重新领取。
                    lock (hot) Evict(claim.JobId);
                    throw;
                }
                lock (hot) {
                    if (keep) hot[claim.JobId] = DateTime.UtcNow;
                    else Evict(claim.JobId);
                    while (hot.Count > Math.Max(0,options.MaxHotProjects)) Evict(hot.MinBy(p => p.Value).Key);
                }
                await queue.ReleaseAsync(claim);
            } catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) {
                log.LogError("队列执行失败 {Type}",ex.GetType().Name);
                await Task.Delay(1000,stop);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken) {
        ready = false;
        force.CancelAfter(TimeSpan.FromSeconds(options.ShutdownGraceSeconds));
        var draining = base.StopAsync(cancellationToken);
        try { await queue.WithdrawAsync(); }
        finally { await draining; }
    }
}
