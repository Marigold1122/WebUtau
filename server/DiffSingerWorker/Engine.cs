using DiffSingerApi.Models;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using System.Text;
using System.Text.Json;
using WebUtau.ServiceCore;

namespace DiffSingerApi.Services;

public partial class SynthesisService {
    internal PublishedVoicebank[] InitializeWorker(ServiceRuntimeOptions options) {
        _externallyScheduled = true;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Preferences.Default.OnnxRunner = options.RequireGpu ? "CUDA" : Environment.GetEnvironmentVariable("MELODY_ONNX_RUNNER") ?? "CPU";
        Preferences.Default.OnnxGpu = 0;
        if (options.RequireGpu && !Onnx.TryValidateCuda(0, out var error))
            throw new GpuValidationException($"CUDA 校验失败，{error}");
        Preferences.Default.AdditionalSingerPath = _voicebanksDir;
        Directory.CreateDirectory(PathManager.Inst.CachePath);
        DocManager.Inst.Initialize(Thread.CurrentThread, TaskScheduler.Default);
        DocManager.Inst.PostOnUIThread = action => {
            DocManager.Inst.mainThread = Thread.CurrentThread;
            action();
        };
        var singers = SingerManager.Inst.Singers;
        singers.Clear();
        foreach (var singer in ClassicSingerLoader.FindAllSingers()) {
            if (singer.SingerType == USingerType.DiffSinger && options.Allows(singer.Id) &&
                Path.GetFullPath(singer.BasePath) == Path.GetFullPath(_voicebanksDir)) singers.TryAdd(singer.Id, singer);
        }
        return singers.Values.Select(s => new PublishedVoicebank(s.Id, s.Name)).ToArray();
    }

    internal SynthesisJob Prepare(InternetJobRecord record, byte[] midi, CancellationToken ct) {
        if (!SingerManager.Inst.Singers.ContainsKey(record.SingerId)) throw new InvalidDataException("声库不可用");
        using var stream = new MemoryStream(midi);
        var job = new SynthesisJob {
            JobId = record.JobId, SingerId = record.SingerId,
            DefaultLanguageCode = DiffSingerPhonemizerSelector.NormalizeLanguageCode(record.Language),
            InitialNoteParams = record.InitialNotes == null ? [] : JsonSerializer.Deserialize<List<NoteParamsEdit>>(record.InitialNotes)!,
            MidiPath = SaveUploadedMidi(stream, "input.mid"), Status = "rendering"
        };
        _jobs[job.JobId] = job;
        PrepareJob(job,ct);
        return job;
    }

    internal void CloseWorker() {
        foreach (var id in _jobs.Keys) Forget(id);
        // 仅删除本进程创建的空临时目录。
        if (Directory.Exists(_outputDir) && !Directory.EnumerateFileSystemEntries(_outputDir).Any())
            Directory.Delete(_outputDir);
    }

    internal void Forget(string id) {
        if (!_jobs.TryRemove(id, out var job)) return;
        CleanupJobOutputArtifacts(id, includeMergedOutput: true);
        TryDeleteFile(job.MidiPath, "清理临时文件", id);
        job.JobCts.Dispose();
        job.RenderGate.Dispose();
        job.CurrentPhraseQuietGate.Dispose();
        job.EditLock.Dispose();
    }

    internal void RestorePhrase(SynthesisJob job, int index, byte[] wav) {
        var phrase = job.Phrases![index];
        phrase.OutputPath = GetPhraseOutputPath(job.JobId,index);
        File.WriteAllBytes(phrase.OutputPath,wav);
        phrase.Status = "completed";
        job.RenderedSet.Add(index);
    }

    internal void Render(SynthesisJob job, CancellationToken ct, Action<int>? publish = null) =>
        RenderPhrases(job, job.AllPhrases!, job.Renderer!, ct, publish);
}

internal sealed class GpuValidationException(string message) : Exception(message);
