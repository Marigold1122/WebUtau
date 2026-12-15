using System.Text.Json;
using DiffSingerApi.Models;
using DiffSingerApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using WebUtau.ServiceCore;
using static DiffSingerApi.Controllers.SynthesisController;

namespace DiffSingerApi.Controllers;

[ApiController, Route("api")]
public sealed class InternetController(InternetSynthesisCoordinator coordinator, RedisJobCoordinator redis,
    PostgresJobRepository jobs, S3ArtifactStore files, MidiBudgetValidator validator, ServiceRuntimeOptions options)
    : ControllerBase, IAsyncActionFilter, IOrderedFilter {
    public int Order => int.MinValue;
    private string Owner => (string)HttpContext.Items["GuestId"]!;
    private InternetJobRecord job = null!;
    private CancellationToken Abort => HttpContext.RequestAborted;

    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) {
        if (context.RouteData.Values["id"] is string id) {
            var owned = await jobs.GetAsync(id, Owner);
            if (owned == null) { context.Result = NotFound(); return; }
            job = owned;
        }
        await next();
    }

    private IActionResult Reject(QueueRejection rejection) {
        Response.Headers.RetryAfter = rejection.RetryAfterSeconds.ToString();
        var status = rejection.Code switch {
            "job_busy" => 409,
            "queue_full" or "worker_unavailable" or "edit_timeout" => 503,
            _ => 429
        };
        return StatusCode(status, new { error = rejection.Code, code = rejection.Code, rejection.RetryAfterSeconds });
    }

    [HttpPost("synthesize")]
    public async Task<IActionResult> Synthesize([FromForm] IFormFile midi, [FromForm] string singerId,
        [FromForm] string? defaultLanguageCode, [FromForm] string? noteParamsJson) {
        if (midi.Length > options.MaxMidiBytes) return BadRequest(new { error = "midi_too_large", code = "midi_too_large" });
        using var buffer = new MemoryStream();
        await midi.CopyToAsync(buffer, Abort);
        if (validator.Validate(buffer) is string code) return BadRequest(new { error = code, code });
        if (!string.IsNullOrWhiteSpace(noteParamsJson)) {
            try {
                var notes = JsonSerializer.Deserialize<List<NoteParamsEdit>>(noteParamsJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (notes == null || OverBudget(options, "initial_notes", notes.Count)) return BadRequest(new { error = "too_many_commands" });
                noteParamsJson = JsonSerializer.Serialize(notes);
            } catch (JsonException) { return BadRequest(new { error = "invalid_note_params" }); }
        } else noteParamsJson = null;
        if (!await redis.HasHealthyWorkerAsync()) return Reject(new("worker_unavailable",options.EstimatedSecondsPerJob));
        if (!(await redis.VoicebanksAsync()).Any(v => v.Id == singerId)) return NotFound();
        var (created, rejection) = await coordinator.SubmitAsync(Owner,singerId,defaultLanguageCode,noteParamsJson,buffer.ToArray());
        return rejection != null ? Reject(rejection) : Ok(new { created!.JobId });
    }

    [HttpGet("jobs/{id}")]
    public async Task<IActionResult> GetJob() {
        var position = job.Status == "queued" ? await redis.GetQueuePositionAsync(job.JobId) : null;
        return Ok(new {
            job.JobId, job.Status, job.Revision, job.Progress, job.Error, sampleRate = 44100, canCancel = job.Active,
            queuePosition = position, estimatedWaitSeconds = position * options.EstimatedSecondsPerJob,
            phrases = job.Phrases?.Select(p => new { p.Index, p.StartMs, p.DurationMs, p.Status })
        });
    }

    [HttpPost("jobs/{id}/priority")]
    public async Task<IActionResult> Priority(PriorityRequest req) {
        await redis.PrioritizeAsync(job.JobId, req.PhraseIndex);
        return Ok(new { ok = true });
    }

    [HttpPost("jobs/{id}/heartbeat")]
    public IActionResult Heartbeat() => job.Active ? Ok(new { ok = true }) : NotFound();

    [HttpDelete("jobs/{id}")]
    public async Task<IActionResult> Delete() {
        await coordinator.RemoveAsync(job);
        return Ok(new { deleted = true });
    }

    [HttpGet("jobs/{id}/pitch")]
    public async Task<IActionResult> Pitch() {
        var json = await jobs.GetPitchAsync(job.JobId, Owner, Abort);
        return json == null ? Conflict(new { error = "pitch_not_ready" }) : Content(json, "application/json");
    }

    [HttpGet("jobs/{id}/phoneme-timings")]
    public async Task<IActionResult> Timings() {
        var json = await jobs.GetPhonemesAsync(job.JobId, Owner, Abort);
        return json == null ? Conflict(new { error = "phonemes_not_ready" }) : Content(json, "application/json");
    }

    [HttpGet("jobs/{id}/download")]
    public Task<IActionResult> Download() => Audio(job.Status == "completed" ? job.OutputKey : null, true);

    [HttpGet("jobs/{id}/phrases/{index:int}")]
    public Task<IActionResult> Phrase(int index) => Audio(job.Phrases?.FirstOrDefault(p => p.Index == index && p.Status == "completed")?.Key, false);

    private async Task<IActionResult> Audio(string? key, bool attachment) {
        Response.Headers.CacheControl = "private, no-store";
        if (key == null) return NotFound();
        return File(await files.OpenReadAsync(key, Abort), "audio/wav", attachment ? job.JobId + ".wav" : null);
    }

    [HttpPost("jobs/{id}/pitch")]
    public Task<IActionResult> PitchEdit(PitchDeviationRequest req) => Edit("pitch", req, req.Deviation?.Count ?? 0);

    [HttpPost("jobs/{id}/note-params")]
    public Task<IActionResult> ParamsEdit(NoteParamsRequest req) => Edit("note_params", req, req.Notes?.Count ?? 0);

    [HttpPost("jobs/{id}/edit-notes")]
    public Task<IActionResult> NotesEdit(EditNotesRequest req) => Edit("edit_notes", req, req.Edits?.Count ?? 0);

    [HttpPost("jobs/{id}/phoneme-timings")]
    public Task<IActionResult> TimingEdit(PhonemeTimingEditRequest req) => Edit("phoneme_timing", req, 1);

    internal static bool OverBudget(ServiceRuntimeOptions options, string type, int count, object? request = null) =>
        count > (type switch {
            "pitch" => options.MaxPitchDeviationPoints,
            "initial_notes" => options.MaxNoteCount,
            "edit_notes" when request is EditNotesRequest { Edits: { Count: > 0 } edits }
                && edits.All(edit => edit?.Action == "lyric") => options.MaxNoteCount,
            _ => options.MaxEditCommandsPerRequest
        });

    private async Task<IActionResult> Edit(string type, object req, int count) {
        if (OverBudget(options, type, count, req)) return BadRequest(new { error = "too_many_commands" });
        if (!await redis.HasHealthyWorkerAsync()) return Reject(new("worker_unavailable",options.EstimatedSecondsPerJob));
        var (result, rejection) = await coordinator.EditAsync(job,type,req,Abort);
        if (rejection != null) return Reject(rejection);
        if (result == null) return NotFound();
        if (result.EditError != null || result.EditResponse == null) return Conflict(new { error = result.EditError ?? "edit_failed" });
        return Ok(result.EditResponse);
    }

    [HttpGet("jobs/{id}/events")]
    public async Task Events() {
        var subscription = await redis.SubscribeAsync(job.JobId);
        try {
            Response.ContentType = "text/event-stream";
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["X-Accel-Buffering"] = "no";
            var current = await jobs.GetAsync(job.JobId,Owner);
            if (current == null) { Response.StatusCode = 404; return; }
            var type = current.Active ? "progress" : current.Status is "completed" or "cancelled" ? current.Status : "failed";
            var initial = JsonSerializer.Serialize(new { type, status = current.Status, revision = current.Revision });
            await Response.WriteAsync($"event: {type}\ndata: {initial}\n\n", Abort);
            await Response.Body.FlushAsync(Abort);
            while (!Abort.IsCancellationRequested && type == "progress") {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Abort);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try {
                    var data = (await subscription.ReadAsync(timeout.Token)).Message.ToString();
                    using var doc = JsonDocument.Parse(data);
                    type = doc.RootElement.GetProperty("type").GetString();
                    await Response.WriteAsync($"event: {type}\ndata: {data}\n\n", Abort);
                } catch (OperationCanceledException) when (!Abort.IsCancellationRequested) {
                    await Response.WriteAsync(": 保活\n\n", Abort);
                    if ((await jobs.GetAsync(job.JobId,Owner))?.Active != true) break;
                }
                await Response.Body.FlushAsync(Abort);
            }
        } finally { await subscription.UnsubscribeAsync(); }
    }
}
