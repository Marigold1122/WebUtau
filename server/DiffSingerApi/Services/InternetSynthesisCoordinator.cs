using System.Text.Json;
using WebUtau.ServiceCore;

namespace DiffSingerApi.Services;

public sealed class InternetSynthesisCoordinator(PostgresJobRepository jobs, RedisJobCoordinator queue,
    S3ArtifactStore files, ServiceRuntimeOptions options, ServiceMetrics metrics) {
    public async Task<(InternetJobRecord? Job, QueueRejection? Rejection)> SubmitAsync(
        string owner, string singer, string? language, string? initial, byte[] midi) {
        var id = Guid.NewGuid().ToString("N");
        var job = new InternetJobRecord(id, owner, singer, language, $"{id}/input.mid", initial);
        // 上传期间保留过期清理记录，只有输入文件完整后才允许对账补投。
        await jobs.CreateAsync(job with { Status = "uploading" });
        try {
            await files.PutBytesAsync(job.MidiKey, midi);
            job = await jobs.SaveAsync(job) ?? throw new InvalidOperationException("上传期间任务已过期");
            var rejection = await queue.EnqueueAsync(job);
            if (rejection == null) {
                metrics.Increment("submitted");
                return (job, null);
            }
            await RemoveAsync(job);
            return (null, rejection);
        } catch {
            await RemoveAsync(job);
            throw;
        }
    }

    public async Task RemoveAsync(InternetJobRecord job) {
        // 将删除标记持久化，清理失败时仍可由过期扫描重试。
        if (!await jobs.ExpireAsync(job.JobId, job.OwnerId)) return;
        await queue.CancelAsync(job.JobId);
        await queue.PublishAsync(job with { Status = "cancelled" });
        await files.DeletePrefixAsync(job.JobId + "/");
        await jobs.DeleteAsync(job.JobId, job.OwnerId);
    }

    public async Task<(InternetJobRecord? Job, QueueRejection? Rejection)> EditAsync(
        InternetJobRecord job, string type, object payload, CancellationToken ct) {
        if (job.Status is not ("completed" or "partial_failed"))
            return (null, new("job_busy", options.EstimatedSecondsPerJob));
        var command = new JobCommandRecord(job.JobId, job.Revision + 1, type, JsonSerializer.SerializeToElement(payload));
        var queued = await jobs.QueueEditAsync(job,command);
        if (queued == null) return (null, new("job_busy", options.EstimatedSecondsPerJob));
        QueueRejection? rejection = null;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try {
            rejection = await queue.EnqueueAsync(queued);
            if (rejection == null) {
                while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(60)) {
                    await Task.Delay(150,ct);
                    var outcome = await jobs.OutcomeAsync(command);
                    if (outcome?.Status != "pending") return Resolve(job,outcome);
                }
            }
        } catch {
            if (await jobs.AbortEditAsync(queued,ct.IsCancellationRequested) != null) {
                await queue.DropWaitingEditAsync(command);
                throw;
            }
            return Resolve(job,await jobs.OutcomeAsync(command));
        }
        // 若提交先赢得任务版本，返回该命令自身的结果，避免把已成功的编辑报告为超时。
        if (await jobs.AbortEditAsync(queued,rejection == null) == null)
            return Resolve(job,await jobs.OutcomeAsync(command));
        await queue.DropWaitingEditAsync(command);
        return (null,rejection ?? new("edit_timeout",options.EstimatedSecondsPerJob));
    }

    internal (InternetJobRecord? Job, QueueRejection? Rejection) Resolve(InternetJobRecord job, EditOutcome? outcome) =>
        outcome?.Status switch {
            "applied" => (job with { EditResponse = outcome.Response, EditError = null, Revision = job.Revision+1 },null),
            "failed" => (job with { EditResponse = null, EditError = outcome.Error ?? "edit_failed" },null),
            "expired" => (null,new("edit_timeout",options.EstimatedSecondsPerJob)),
            _ => (null,null)
        };
}
