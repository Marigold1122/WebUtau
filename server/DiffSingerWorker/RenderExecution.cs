using System.Diagnostics;
using System.Text.Json;
using DiffSingerApi.Controllers;
using DiffSingerApi.Models;
using DiffSingerApi.Services;
using Microsoft.AspNetCore.Mvc;
using WebUtau.ServiceCore;
using static DiffSingerApi.Controllers.SynthesisController;

namespace DiffSingerWorker;

internal sealed class RenderExecution(SynthesisService engine, ServiceRuntimeOptions options,
    PostgresJobRepository jobs, RedisJobCoordinator queue, S3ArtifactStore files,
    ServiceMetrics metrics, ILogger log) {
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly SynthesisController edits = new(engine);
    private InternetJobRecord state = null!;
    private SynthesisJob job = null!;
    private string prefix = "";

    public async Task<bool> ExecuteAsync(QueueClaim claim, InternetJobRecord original, CancellationToken force) {
        if (!await queue.RenewAsync(claim)) return false;
        state = original;
        prefix = $"{claim.JobId}/{claim.Lease}";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(force);
        var watch = WatchAsync(claim,cancel);
        var started = Stopwatch.GetTimestamp();
        try {
            await SaveAsync(state with { WorkerId = options.WorkerId, Status = "preparing", Progress = "正在准备合成" });
            await PrepareAsync(cancel.Token);
            await Task.Run(() => engine.Render(job,cancel.Token,
                index => PublishPhraseAsync(index,cancel.Token).GetAwaiter().GetResult()),cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            var complete = job.Status == "completed" && job.OutputPath != null &&
                state.Phrases is { Length: > 0 } && state.Phrases.All(p => p.Key != null && p.Status == "completed");
            string? key = null;
            if (complete) {
                key = prefix+"/mix.wav";
                await UploadAsync(key,job.OutputPath!,cancel.Token);
            }
            var status = complete ? "completed" : "partial_failed";
            await SaveAsync(state with { Status = status, OutputKey = key, Progress = null,
                Error = complete ? null : "部分短语或合并音频生成失败" });
            metrics.Increment(status);
            return complete;
        } catch (Exception ex) {
            var cancelled = cancel.IsCancellationRequested;
            metrics.Increment(cancelled ? "cancelled" : "failed");
            log.LogWarning("任务 {JobId} 处理失败 {Type}",claim.JobId,ex.GetType().Name);
            if (await queue.RenewAsync(claim)) {
                var rejected = state.Pending != null && !cancelled;
                var failure = rejected
                    ? state with { Status = state.PreviousStatus!, Pending = null, PreviousStatus = null, Progress = null,
                        EditError = ex is InvalidDataException ? "edit_rejected" : "edit_failed" }
                    : state with { Status = cancelled ? "cancelled" : "failed", Pending = null, Progress = null,
                        OutputKey = null, Error = cancelled ? "任务已取消" : "合成失败" };
                var saved = state.Pending != null && !await jobs.CanApplyAsync(state.Pending)
                    ? await jobs.AbortEditAsync(state,true)
                    : await jobs.SaveAsync(failure,state.Pending,"failed");
                if (saved != null) await queue.PublishAsync(saved);
                else if (await jobs.GetAsync(claim.JobId,claim.OwnerId) == null)
                    await files.DeletePrefixAsync(claim.JobId+"/");
            }
            return false;
        } finally {
            cancel.Cancel();
            await watch;
            metrics.Observe("job_duration",Stopwatch.GetElapsedTime(started));
        }
    }

    private async Task WatchAsync(QueueClaim claim, CancellationTokenSource cancel) {
        try {
            for (int i=0; !cancel.IsCancellationRequested; i++) {
                if (await queue.CancelledAsync(claim.JobId) || (i%20 == 0 && !await queue.RenewAsync(claim))) {
                    cancel.Cancel();
                    return;
                }
                if (job != null && await queue.PriorityAsync(claim.JobId) is int index)
                    lock (job.RenderLock) job.PriorityPhraseIndex = index;
                await Task.Delay(400,cancel.Token);
            }
        } catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception) { cancel.Cancel(); }
    }

    private async Task SaveAsync(InternetJobRecord updated, JobCommandRecord? applied = null, JobDetails? details = null) {
        state = await jobs.SaveAsync(updated,applied,details: details) ?? throw new OperationCanceledException("任务已删除或版本已变化");
        try { await queue.PublishAsync(state); }
        catch (Exception) { metrics.Increment("event_errors"); }
    }

    private async Task PrepareAsync(CancellationToken ct) {
        var cached = engine.GetJob(state.JobId);
        if (cached != null && cached.Revision == state.Revision && cached.Status == "completed") {
            job = cached;
            metrics.Increment("hot_hits");
        } else {
            engine.Forget(state.JobId);
            var midi = await files.GetBytesAsync(state.MidiKey,ct);
            job = await Task.Run(() => engine.Prepare(state,midi,ct),ct);
            foreach (var command in await jobs.CommandsAsync(state)) {
                ct.ThrowIfCancellationRequested();
                Apply(command, replay:true);
            }
            // 重建时按短语时间校验旧产物。缺失或分段发生变化的短语由渲染循环补齐。
            foreach (var saved in state.Phrases ?? []) {
                if (saved.Key == null || saved.Index >= job.Phrases!.Count) continue;
                var phrase = job.Phrases[saved.Index];
                if (Math.Abs(phrase.StartMs-saved.StartMs)>0.01 || Math.Abs(phrase.DurationMs-saved.DurationMs)>0.01) continue;
                engine.RestorePhrase(job,saved.Index,await files.GetBytesAsync(saved.Key,ct));
            }
        }
        ct.ThrowIfCancellationRequested();
        var pending = state.Pending;
        // 应用仅修改本进程缓存，提交时再次核对命令和任务版本。竞争失败会逐出缓存。
        if (pending != null && !await jobs.CanApplyAsync(pending))
            throw new OperationCanceledException("编辑已过期");
        var response = pending == null ? state.EditResponse : Apply(pending,replay:false);
        job.Revision = pending?.Revision ?? state.Revision;
        job.Status = "rendering";
        var phrases = job.Phrases!.Select(p => new PhraseSnapshot(p.Index,p.StartMs,p.DurationMs,p.Status,
            p.Status == "completed" ? state.Phrases?[p.Index].Key : null)).ToArray();
        var pitch = (OkObjectResult)edits.GetPitch(job.JobId);
        string? phonemes = null;
        try { phonemes = JsonSerializer.Serialize(engine.GetPhonemeTimings(job),Web); }
        catch (PhonemeTimingReadException) { metrics.Increment("phonemes_unavailable"); }
        await SaveAsync(state with {
            Status = "rendering", Revision = job.Revision, Phrases = phrases, Progress = "正在渲染短语",
            Pending = null,
            EditResponse = response, PreviousStatus = null, Error = null, OutputKey = null
        }, pending, new JobDetails(JsonSerializer.Serialize(pitch.Value,Web), phonemes));
    }

    private JsonElement Apply(JobCommandRecord command,bool replay) {
        var id = command.JobId;
        var payload = command.Payload;
        IActionResult result;
        switch (command.CommandType) {
            case "pitch":
                result = edits.ApplyPitchDeviation(id,payload.Deserialize<PitchDeviationRequest>()!);
                break;
            case "note_params":
                result = edits.ApplyNoteParams(id,payload.Deserialize<NoteParamsRequest>()!);
                break;
            case "edit_notes":
                var request = payload.Deserialize<EditNotesRequest>()!;
                if (request.Edits == null || request.Edits.Any(e => e.Position < 0 || e.Duration < 0 || e.NewPosition < 0 ||
                    e.Tone is < 0 or > 127 || e.NewTone is < 0 or > 127 ||
                    job.Project!.timeAxis.TickPosToMsPos((double)(e.NewPosition ?? e.Position)+e.Duration) > options.MaxSongDurationSeconds*1000L))
                    throw new InvalidDataException("音符编辑超限");
                job.ValidateEditedNotes = () => ValidateBudget(job.VoiceParts!,options,
                    tick => job.Project!.timeAxis.TickPosToMsPos(tick));
                try { result = edits.EditNotes(id,request); }
                finally { job.ValidateEditedNotes = null; }
                break;
            case "phoneme_timing":
                var timing = payload.Deserialize<PhonemeTimingEditRequest>()!;
                if (replay) timing.ClientRevision = "";
                result = edits.ApplyPhonemeTiming(id,timing);
                break;
            default: throw new InvalidDataException("不支持的编辑类型");
        }
        if (result is not OkObjectResult ok) throw new InvalidDataException("编辑未通过校验");
        return JsonSerializer.SerializeToElement(ok.Value,Web);
    }

    internal static void ValidateBudget(IEnumerable<OpenUtau.Core.Ustx.UVoicePart> parts,
        ServiceRuntimeOptions options, Func<double,double> milliseconds) {
        var count = 0;
        foreach (var part in parts) {
            foreach (var note in part.notes) {
                var end = (double)part.position + note.position + note.duration;
                if (++count > options.MaxNoteCount || end > int.MaxValue ||
                    milliseconds(end) > options.MaxSongDurationSeconds * 1000L)
                    throw new InvalidDataException("音符编辑超限");
            }
        }
    }

    private async Task UploadAsync(string key,string path,CancellationToken ct) =>
        await files.PutBytesAsync(key,await File.ReadAllBytesAsync(path,ct),ct);

    private async Task PublishPhraseAsync(int index,CancellationToken ct) {
        var phrase = job.Phrases![index];
        string? key = null;
        if (phrase.Status == "completed") {
            key = $"{prefix}/p{index}.wav";
            await UploadAsync(key,phrase.OutputPath!,ct);
        }
        state.Phrases![index] = state.Phrases[index] with { Status = phrase.Status, Key = key };
        await SaveAsync(state with { Progress = $"正在渲染短语（{job.RenderedSet.Count}/{job.Phrases.Count}）" });
    }
}
