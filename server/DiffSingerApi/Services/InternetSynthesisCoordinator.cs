using System.Text.Json;
using WebUtau.ServiceCore;

namespace DiffSingerApi.Services;

public sealed class InternetSynthesisCoordinator(PostgresJobRepository jobs, RedisJobCoordinator queue,
    S3ArtifactStore files, ServiceRuntimeOptions options, ServiceMetrics metrics) {
    public async Task<(InternetJobRecord? Job, QueueRejection? Rejection)> SubmitAsync(
        string owner, string singer, string? language, string? initial, byte[] midi) {
        var id = Guid.NewGuid().ToString("N");
        var job = new InternetJobRecord(id, owner, singer, language, $"{id}/input.mid", initial);
        await jobs.CreateAsync(job);
        try {
            await files.PutBytesAsync(job.MidiKey, midi);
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
        var queued = await jobs.SaveAsync(job with {
            Pending = command, Status = "queued", PreviousStatus = job.Status, EditResponse = null, EditError = null
        });
        if (queued == null) return (null, new("job_busy", options.EstimatedSecondsPerJob));
        QueueRejection? rejection;
        try { rejection = await queue.EnqueueAsync(queued); }
        catch {
            await jobs.SaveAsync(job with { Version = queued.Version });
            throw;
        }
        if (rejection != null) {
            await jobs.SaveAsync(job with { Version = queued.Version });
            return (null, rejection);
        }
        // 前端需要同步获得受影响短语，但无需等待完整音频。只轮询命令是否已应用。
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline) {
            await Task.Delay(150, ct);
            if (!await jobs.EditReadyAsync(job.JobId,job.OwnerId)) continue;
            return (await jobs.GetAsync(job.JobId, job.OwnerId), null);
        }
        return (null, new("edit_timeout", options.EstimatedSecondsPerJob));
    }
}
